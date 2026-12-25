// El Tailscale que lleva Puente dentro, contra un servidor de coordinacion de pruebas que corre en este mismo equipo: ni hace
// falta cuenta ni se sale a Internet. Son tres procesos: el servidor (red\prueba), el equipo al que se conecta y este, que llama.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using Puente.Host;
using Puente.Net;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaTailscale
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }
        static bool Until(int ms, Func<bool> f) { return PruebaSesion.Until(ms, f); }

        /// <summary>Donde estan los programas para las pruebas (el cliente y el servidor oficiales), que se compilan con pruebas\red\compilar.ps1.</summary>
        public static string Bin(string name)
        {
            string at = Environment.GetEnvironmentVariable("PUENTE_RED") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\red\dist");
            return Path.GetFullPath(Path.Combine(at, name));
        }

        /// <summary>Un proceso hijo con el que se habla por lineas.</summary>
        public sealed class Child : IDisposable
        {
            readonly Process p; readonly List<string> lines = new List<string>(); readonly string label;
            public Child(string label, string exe, string arguments)
            {
                this.label = label;
                var i = new ProcessStartInfo(exe, arguments); i.UseShellExecute = false; i.CreateNoWindow = true; i.RedirectStandardInput = i.RedirectStandardOutput = true; i.StandardOutputEncoding = Encoding.UTF8;
                p = Process.Start(i); p.StandardInput.WriteLine(); // .NET puede empezar con una marca de codificacion: que no estropee la primera orden
                Util.Start("Hijo", ThreadPriority.Normal, delegate { string l; while ((l = p.StandardOutput.ReadLine()) != null) { if (Log.Console) Console.WriteLine("    [" + label + "] " + l); lock (lines) lines.Add(l); } });
            }
            public void Say(string line) { p.StandardInput.WriteLine(line); p.StandardInput.Flush(); }
            /// <summary>Espera una linea que empiece asi, la quita y devuelve el resto; null si no llega.</summary>
            public string Wait(string start, int ms)
            {
                string found = null;
                Until(ms, delegate { lock (lines) { int at = lines.FindIndex(l => l.StartsWith(start)); if (at < 0) return false; found = lines[at].Substring(start.Length); lines.RemoveRange(0, at + 1); return true; } });
                return found;
            }
            public void Dispose() { try { p.StandardInput.Close(); } catch (IOException) { } if (!p.WaitForExit(6000)) { Console.WriteLine("  ({0} no se cierra solo)", label); try { p.Kill(); } catch (InvalidOperationException) { } } p.Dispose(); }
        }

        /// <summary>Para un proceso hijo: que use el servidor de las pruebas, si lo hay.</summary>
        public static void Prepare()
        {
            string control = Environment.GetEnvironmentVariable("PUENTE_CONTROL"); if (string.IsNullOrEmpty(control)) return;
            TailscaleNode.TestControl = control;
        }

        // Con el Tailscale de verdad, hasta donde se llega sin una cuenta: que de la pagina para iniciar sesion.
        static void RealLogin()
        {
            Console.WriteLine("Con el servidor de Tailscale"); double t = Clock.Ms;
            string f = Path.Combine(PruebaSesion.Folder, "real"); Directory.CreateDirectory(f);
            using (var n = new TailscaleNode(App.Settings.Load(f, false), "prueba", false, null, delegate { }, (s, from) => s.Close(), q => null))
            {
                bool page = Until(30000, () => n.LoginUrl != "");
                Check(string.Format("da la página para iniciar sesión, en {0:0.0} s{1}", (Clock.Ms - t) / 1000, page ? "" : ": " + n.Net.State + " " + n.Error), page && TailscaleNode.IsLogin(n.LoginUrl) && n.LoginUrl.StartsWith("https://login.tailscale.com/") && n.Net.State == TailscaleState.NeedsLogin);
            }
        }

        // Con Puente instalado, el nodo es del servicio: la ventana lo ve y sale a traves de el.
        static void AsService()
        {
            Console.WriteLine("Con el servicio");
            string folder = Path.Combine(PruebaSesion.Folder, "servicio"), pipe = "PuentePrueba-" + Guid.NewGuid().ToString("N"), end = @"Local\" + pipe;
            using (var control = new Child("servidor", Bin("RedPrueba.exe"), ""))
            {
                string url = "http" + control.Wait("http", 15000); Environment.SetEnvironmentVariable("PUENTE_CONTROL", url);
                using (var other = new Child("otro", System.Reflection.Assembly.GetExecutingAssembly().Location, "tailscale otro " + url))
                {
                    control.Say(other.Wait("entrar ", 20000) ?? ""); string[] ready = (other.Wait("listo ", 20000) ?? "").Split(' '); if (ready.Length != 3) { Check("el otro equipo está listo", false); return; }
                    PruebaAgente.Change(folder, s => { s.Discoverable = false; s.AllowAudio = false; s.Port = PruebaAgente.FreePort(); s.TailscaleEnabled = true; });
                    using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, end))
                    using (Process p = PruebaAgente.Launch("agente hijo \"" + folder + "\" " + pipe + " " + end + " " + Process.GetCurrentProcess().Id))
                    using (var access = new Puente.Service.PipeAccess(pipe))
                    {
                        Check("la ventana recibe la página para iniciar sesión", Until(20000, () => access.State.TailLogin != "") && access.State.TailEnabled && access.State.TailState == TailscaleState.NeedsLogin);
                        string first = access.State.TailLogin; access.TailLogin(); Thread.Sleep(1500); Check("y puede pedir otra", access.State.TailLogin != "");
                        control.Say(access.State.TailLogin);
                        Check("al iniciar sesión, queda en marcha", Until(20000, () => access.State.TailState == TailscaleState.Running && Tailscale.Last.State == TailscaleState.Running));
                        Check("la ventana encuentra al otro por su número, a través del servicio", Until(15000, () => Discovery.Find(ready[1]) != null));
                        using (var v = new PruebaSesion.View(ready[1], ready[2], null)) Check("y conecta" + (v.WaitActive(15000) ? "" : ": " + v.Client.Detail), v.Active && v.Client.RouteText == "Por Tailscale" && Until(5000, () => v.Count > 0));
                        PruebaAgente.Change(folder, s => s.TailscaleEnabled = false);
                        Check("al desactivarlo en los ajustes del servicio, la ventana también lo deja", Until(10000, () => !access.State.TailEnabled && Tailscale.Last.State != TailscaleState.Running));
                        stop.Set(); Check("el servicio termina bien", p.WaitForExit(15000) && p.ExitCode == 0); if (!p.HasExited) p.Kill();
                    }
                }
            }
        }

        public static int Run(string[] args)
        {
            if (!File.Exists(Bin("RedPrueba.exe"))) { Console.WriteLine("Falta RedPrueba.exe: se compila con pruebas\\red\\compilar.ps1"); return 2; }
            PruebaSesion.Prepare(); TailNet.TestNoDirect = Environment.GetEnvironmentVariable("PUENTE_SIN_DIRECTO") != null;
            try
            {
                if (args.Length > 1 && args[0] == "otro") { TailscaleNode.TestControl = args[1]; Other(); return 0; }
                if (args.Length > 0 && args[0] == "real") { RealLogin(); return PruebaRed.Finish(); }
                if (args.Length > 0 && args[0] == "servicio") { AsService(); return PruebaRed.Finish(); }
                All(args.Length > 0 ? args[0] : "");
            }
            finally { PruebaSesion.CleanUp(); }
            return PruebaRed.Finish();
        }

        // ------------------------------------------------------------ el otro equipo

        static void Other()
        {
            const string password = "siempre-la-misma"; // la temporal cambia cada vez que se abre
            Func<HostServer> open = () => PruebaSesion.NewHost("otro", x => { x.TailscaleEnabled = true; x.Discoverable = true; x.SetPermanentPassword(password); });
            HostServer s = open();
            try
            {
                string shown = ""; object gate = new object();
                Action tell = delegate
                {
                    lock (gate)
                    {
                        TailscaleNode t = s.Tail; if (t == null) return;
                        string now = t.Net.State == TailscaleState.Running && t.Net.Own != "" ? "listo " + t.Net.Own + " " + s.Settings.DeviceId + " " + password : t.LoginUrl != "" ? "entrar " + t.LoginUrl : "estado " + t.Net.State;
                        if (now != shown) { shown = now; Console.WriteLine(now); }
                    }
                };
                s.Changed += tell; tell();
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    if (line == "sin directo") TailNet.TestNoDirect = true;
                    if (line == "directo") TailNet.TestNoDirect = false;
                    if (line == "cerrar") { s.Dispose(); Console.WriteLine("cerrado"); }
                    if (line == "abrir") { shown = ""; s = open(); s.Changed += tell; tell(); }
                    if (line == "apagar") { s.Settings.TailscaleEnabled = false; s.Apply(); Console.WriteLine("apagado"); }
                    if (line == "encender") { shown = ""; s.Settings.TailscaleEnabled = true; s.Apply(); }
                }
            }
            finally { s.Dispose(); }
        }

        // ------------------------------------------------------------ este

        // Partes: conectar, cortes, apagar, rapida y lenta. Se pueden ejecutar a la vez, menos rapida.
        static void All(string part)
        {
            using (var control = new Child("servidor", Bin("RedPrueba.exe"), ""))
            {
                string url = control.Wait("http", 15000);
                Check("servidor de pruebas en marcha", url != null); if (url == null) return;
                TailscaleNode.TestControl = "http" + url;
                EnlaceLento slow = null;
                if (part == "lenta")
                {
                    // Todo por el servidor de reserva, y para llegar a el, una linea de 20 Mb/s.
                    Environment.SetEnvironmentVariable("PUENTE_SIN_DIRECTO", "1"); TailNet.TestNoDirect = true;
                    control.Say("derp"); slow = new EnlaceLento(int.Parse(control.Wait("derp ", 5000)), 20, 12); control.Say("derp " + slow.Port);
                }
                double t = Clock.Ms;
                using (var other = new Child("otro", System.Reflection.Assembly.GetExecutingAssembly().Location, "tailscale otro " + TailscaleNode.TestControl))
                using (HostServer here = PruebaSesion.NewHost("aqui", x => { x.AccessEnabled = false; x.TailscaleEnabled = true; }))
                {
                    Console.WriteLine("Entrar en la cuenta");
                    string login = other.Wait("entrar ", 20000);
                    Check(string.Format("el otro equipo da la página donde iniciar sesión, en {0:0.0} s", (Clock.Ms - t) / 1000), login != null);
                    Check("y este también", Until(10000, () => here.Tail.LoginUrl != "") && here.Tail.Net.State == TailscaleState.NeedsLogin);
                    if (login == null || here.Tail.LoginUrl == "") return;
                    if (part == "") Check("sin sesión iniciada no se busca por ahí", Discovery.Find("123456789") == null);
                    t = Clock.Ms; control.Say(login); control.Say(here.Tail.LoginUrl);
                    string[] ready = (other.Wait("listo ", 20000) ?? "").Split(' ');
                    Check(string.Format("al iniciar sesión se unen los dos, en {0:0.0} s", (Clock.Ms - t) / 1000), ready.Length == 3 && Until(10000, () => here.Tail.Net.State == TailscaleState.Running));
                    if (ready.Length != 3) return;
                    Check("ya no pide la página", here.Tail.LoginUrl == "" && here.Tail.Error == "");
                    Check("este ve al otro", Until(10000, () => here.Tail.Net.Peers.Any(p => p.ToString() == ready[0])));

                    if (part == "" || part == "conectar") Connect(ready);
                    if (part == "" || part == "cortes") Cuts(here, other, ready);
                    if (part == "rapida") Speed(ready, 400);
                    if (part == "lenta") { Speed(ready, 25); slow.Dispose(); }
                    if (part == "" || part == "apagar") Off(here, other, ready, control);
                }
            }
        }

        static void Connect(string[] ready)
        {
            Console.WriteLine("Encontrarlo");
            double t = Clock.Ms; string at = Discovery.Find(ready[1]);
            Check(string.Format("por su número, en {0:0} ms", Clock.Ms - t), at == ready[0]);
            t = Clock.Ms; at = Discovery.Find(ready[1]);
            Check(string.Format("otra vez, en {0:0} ms", Clock.Ms - t), at == ready[0]);
            Check("aparece en la lista", Discovery.Search(1500, "").Any(h => h.Id == ready[1] && h.Address.ToString() == ready[0] && h.Name == Environment.MachineName));
            Check("un número que no es de nadie, no", Discovery.Find("123456789") == null);

            Console.WriteLine("Conectar");
            t = Clock.Ms;
            using (var v = new PruebaSesion.View(ready[1], ready[2], null))
            {
                Check(string.Format("por su número, en {0:0.0} s{1}", (v.WaitActive(15000) ? Clock.Ms - t : 0) / 1000, v.Active ? "" : ": " + v.Client.Detail), v.Active && v.Client.RouteText == "Por Tailscale" && !v.Client.Relayed);
                Check("llega vídeo", Until(5000, () => v.Count > 30));
                Check(string.Format("retardo de {0:0.0} ms", v.Client.Rtt), v.Client.Rtt >= 0 && v.Client.Rtt < 30);
            }
            using (var v = new PruebaSesion.View(ready[0], ready[2], null)) Check("por su dirección en Tailscale" + (v.WaitActive(15000) ? "" : ": " + v.Client.Detail), v.Active && v.Client.RouteText == "Por Tailscale");
            using (var v = new PruebaSesion.View(ready[1], "no es esta", null)) Check("con otra contraseña no se entra", v.WaitEnd(15000) && v.Client.PasswordRejected);
            using (var c = new PruebaArchivos.Copier(ready[1], ready[2])) Check("para copiar archivos" + (c.WaitActive(15000) ? "" : ": " + c.Client.Detail), c.Active && c.Client.RouteText == "Por Tailscale");
        }

        static void Cuts(HostServer here, Child other, string[] ready)
        {
            Console.WriteLine("Cortes"); double t;
            using (var v = new PruebaSesion.View(ready[1], ready[2], null))
            {
                Check("conecta" + (v.WaitActive(15000) ? "" : ": " + v.Client.Detail), v.Active);
                IPAddress to = IPAddress.Parse(ready[0]); Check("directamente", Until(10000, () => here.Tail.Traffic.Path(to) != "")); Console.WriteLine("     por " + here.Tail.Traffic.Path(to));
                Func<int, bool> alive = delegate(int ms) { int n = v.Count; bool good = true; for (double t0 = Clock.Ms; Clock.Ms - t0 < ms; Thread.Sleep(50)) good &= v.Active; return good && v.Count > n + 5; };
                TailNet.TestNoDirect = true; other.Say("sin directo");
                Check("si se pierde el camino directo, sigue por la reserva sin cortarse", alive(13000) && here.Tail.Traffic.Path(to) == "");
                TailNet.TestNoDirect = false; other.Say("directo"); t = Clock.Ms;
                Check("y cuando se puede, vuelve al directo", Until(20000, () => here.Tail.Traffic.Path(to) != "") && alive(1500)); Console.WriteLine("     en {0:0.0} s", (Clock.Ms - t) / 1000);
                other.Say("cerrar");
                Check("si el otro equipo se apaga, se nota", Until(15000, () => !v.Active)); other.Wait("cerrado", 8000); other.Say("abrir");
                t = Clock.Ms; Check(string.Format("y al encenderlo vuelve solo, sin iniciar sesión otra vez, en {0:0.0} s", (v.WaitActive(40000) ? Clock.Ms - t : 0) / 1000), v.Active && v.Client.RouteText == "Por Tailscale");
            }
        }

        // A que velocidad se copia un archivo y cuanto se retrasan mientras tanto las ordenes.
        static void Speed(string[] ready, int mb)
        {
            string big = Path.Combine(PruebaSesion.Folder, "grande.bin"); PruebaArchivos.Fill(big, (long)mb << 20, 1);
            using (var v = new PruebaSesion.View(ready[1], ready[2], null))
            {
                Check("conecta" + (v.WaitActive(20000) ? "" : ": " + v.Client.Detail), v.Active);
                Thread.Sleep(6000); var calm = new List<double>(); for (int i = 0; i < 20; i++) { Thread.Sleep(100); calm.Add(v.Client.Rtt); }
                Console.WriteLine("  sin copiar: {0} f/s, órdenes {1:0.0} ms, imagen {2:0} ms", v.Player.Stats().Fps, calm.Average(), v.Player.Stats().LatencyMs);
                foreach (bool upload in new[] { true, false })
                {
                    double t = Clock.Ms; var rtt = new List<double>(); var fps = new List<double>();
                    CopyJob j = v.Client.Files.Copy(upload, big, Path.Combine(PruebaSesion.Folder, "copia" + upload));
                    while (!PruebaArchivos.Finished(j) && Clock.Ms - t < 45000) { Thread.Sleep(100); rtt.Add(v.Client.Rtt); fps.Add(v.Player.Stats().Fps); }
                    double s = (Clock.Ms - t) / 1000; rtt.Sort();
                    Console.WriteLine("  {0}: {1:0.0} MB/s, {2:0} f/s, órdenes {3:0} ms (peor {4:0}), imagen {5:0} ms", upload ? "enviando" : "trayendo", mb / s, fps.Count > 0 ? fps.Average() : -1, rtt.Count > 0 ? rtt[rtt.Count / 2] : -1, rtt.Count > 0 ? rtt[rtt.Count - 1] : -1, v.Player.Stats().LatencyMs);
                    Check("copia entera", j.State == CopyState.Done);
                    Check("las órdenes no se retrasan mucho", rtt.Count == 0 || rtt[rtt.Count / 2] < calm.Average() + 150);
                }
            }
        }

        static void Off(HostServer here, Child other, string[] ready, Child control)
        {
            Console.WriteLine("Apagar y salir"); double t;
            other.Say("cerrar"); other.Wait("cerrado", 8000);
            t = Clock.Ms; using (var v = new PruebaSesion.View(ready[0], ready[2], null)) Check(string.Format("con el otro apagado se explica en {0:0.0} s: {1}", (v.WaitEnd(30000) ? Clock.Ms - t : 0) / 1000, v.Client.Detail), v.Client.Phase == Phase.Ended && v.Client.Unreachable);
            other.Say("abrir"); Check("al abrirlo sigue en la cuenta", other.Wait("listo ", 20000) != null);
            Check("y se le encuentra", Until(15000, () => Discovery.Find(ready[1]) != null));
            other.Say("apagar"); other.Wait("apagado", 5000); other.Say("encender");
            string page = other.Wait("entrar ", 25000); Check("al desactivarlo sale de la cuenta: si se vuelve a activar, pide iniciar sesión", page != null);
            control.Say(page); Check("y al hacerlo, vuelve", other.Wait("listo ", 20000) != null && Until(15000, () => Discovery.Find(ready[1]) != null));
            string mine = Path.Combine(here.Settings.Folder, @"tailscale\identidad"); Check("las claves de este equipo están en su carpeta", File.Exists(Path.Combine(mine, "claves.json")));
            here.Settings.TailscaleEnabled = false; here.Apply();
            Check("al desactivarlo aquí se borran y deja de buscar por ahí", Until(10000, () => !Directory.Exists(mine)) && Discovery.Find(ready[1]) == null);
            here.Settings.TailscaleEnabled = true; here.Apply(); Check("para volver a entrar da otra página", Until(15000, () => here.Tail.LoginUrl != ""));
        }
    }
}
