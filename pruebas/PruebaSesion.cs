// Pruebas de sesion completa: equipo controlado y visor en el mismo proceso, unidos por 127.0.0.1.
// La pantalla es sintetica y los clics se interceptan, asi que no tocan nada del equipo donde se ejecutan.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using Puente.App;
using Puente.Host;
using Puente.Native;
using Puente.Net;
using Puente.Video;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaSesion
    {
        public static string Folder;
        static PatternCapture pattern;
        public static PatternCapture Pattern { get { return pattern; } }
        static bool quiet; // las imagenes nuevas nacen quietas
        public static bool Quiet { set { quiet = value; } }
        static int cardFaults;
        /// <summary>Las siguientes veces que se abra la pantalla falla la tarjeta grafica.</summary>
        public static int CardFaults { get { return cardFaults; } set { cardFaults = value; } }
        static int width = 1920, height = 1080;
        static readonly List<Win32.INPUT> inputs = new List<Win32.INPUT>();
        static Action<Win32.INPUT> onInput;

        /// <summary>Un router que no contesta. El de verdad no se toca en ninguna prueba.</summary>
        public static readonly IPEndPoint NoRouter = new IPEndPoint(IPAddress.Loopback, 9);

        public static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        public static bool Until(int ms, Func<bool> f)
        {
            double limit = Clock.Ms + ms;
            while (!f()) { if (Clock.Ms > limit) return false; Thread.Sleep(3); }
            return true;
        }

        public static void Prepare()
        {
            Folder = Path.Combine(Path.GetTempPath(), "PuentePruebas-" + System.Diagnostics.Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(Folder);
            HostServer.LoopbackOnly = true;
            Puente.Shared.Folders.TestDesktop = Path.Combine(Folder, "escritorio"); Directory.CreateDirectory(Puente.Shared.Folders.TestDesktop); // en el de verdad no se deja nada
            Discovery.TestPort = PruebaRed.FreeUdpPort(); // uno por proceso: ni se cruzan entre si ni con el Puente del usuario
            RouterPort.TestTarget = NoRouter;
            ScreenSender.TestSource = delegate(Gpu g)
            {
                if (cardFaults > 0) { cardFaults--; throw new NativeException("Fallo simulado de la tarjeta", TransformadorSimulado.E_FAIL); }
                var p = new PatternCapture(g, width, height, 60); p.Moving = !quiet; pattern = p; return p;
            };
            InputInjector.TestSink = delegate(Win32.INPUT[] list)
            {
                Action<Win32.INPUT> h = onInput;
                foreach (Win32.INPUT i in list) { lock (inputs) inputs.Add(i); if (h != null) h(i); }
            };
        }

        /// <summary>Borra solo la carpeta temporal que ha creado esta misma ejecucion.</summary>
        public static void CleanUp() { try { Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

        /// <summary>Lo que se habria inyectado en este equipo desde la ultima vez.</summary>
        public static List<Win32.INPUT> TakeInputs() { lock (inputs) { List<Win32.INPUT> l = inputs.ToList(); inputs.Clear(); return l; } }

        public static HostServer NewHost(string name, Action<Settings> change)
        {
            Settings s = Settings.Load(Path.Combine(Folder, name), false);
            s.Port = 0; s.Discoverable = false; s.InternetEnabled = false; // de fabrica viene encendido: aqui, solo quien lo pida
            if (change != null) change(s);
            var h = new HostServer(s, false);
            h.Apply();
            return h;
        }

        public sealed class View : IDisposable
        {
            public readonly VideoPlayer Player;
            public readonly RemoteClient Client;
            public readonly List<Phase> Phases = new List<Phase>();
            public double Presented; public int Count;

            public View(string address, string password, Action<RemoteClient.Access> more)
            {
                Player = new VideoPlayer(IntPtr.Zero, 0, 0);
                Player.Presented = delegate { Presented = Clock.Ms; Count++; };
                var a = new RemoteClient.Access(); a.Address = address; a.Password = password;
                if (more != null) more(a);
                var o = new ViewOptions(); o.Audio = false; o.Clipboard = false; // no tocar el portapapeles ni los altavoces reales
                Client = new RemoteClient(a, o, Player);
                Client.Changed += delegate { lock (Phases) if (Phases.Count == 0 || Phases[Phases.Count - 1] != Client.Phase) Phases.Add(Client.Phase); };
            }
            public bool Active { get { return Client.Phase == Phase.Active; } }
            public bool WaitActive(int ms) { return Until(ms, () => Active || Client.Phase == Phase.Ended) && Active; }
            public bool WaitEnd(int ms) { return Until(ms, () => Client.Phase == Phase.Ended); }
            public void Dispose() { Client.Dispose(); Player.Dispose(); }
        }

        /// <summary>La imagen del visor es identica, pixel a pixel, a la del equipo.</summary>
        public static bool Same(View v)
        {
            byte[] a = pattern.Pixels, b = v.Player.Snapshot();
            if (b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i += 4) if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2]) return false;
            return true;
        }
        /// <summary>Milisegundos hasta que la imagen es identica, o -1.</summary>
        public static double UntilSame(View v, int ms)
        {
            double t = Clock.Ms;
            while (Clock.Ms - t < ms) { if (Same(v)) return Clock.Ms - t; Thread.Sleep(30); }
            return -1;
        }

        // ------------------------------------------------------------ sesion en red rapida

        public static void Basic()
        {
            using (HostServer host = NewHost("basica", null))
            using (var link = new EnlaceLento(host.Port, 0, 0))
            {
                Console.WriteLine("Conexión");
                double t = Clock.Ms;
                using (var v = new View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
                {
                    bool ok = v.WaitActive(10000);
                    double active = Clock.Ms - t;
                    Check("entra con la contraseña temporal", ok);
                    if (!ok) { Console.WriteLine("  motivo: " + v.Client.Detail); return; }
                    Check("aparece la imagen", Until(5000, () => v.Count > 0));
                    Console.WriteLine("  sesión en {0:0} ms, imagen en {1:0} ms", active, Clock.Ms - t);
                    Check("el visor sabe con quién habla", v.Client.Host.Computer == Environment.MachineName && v.Client.HostTag.Length == 8 && v.Client.Screens.Count == 1);
                    Check("el equipo sabe quién mira", host.Session != null && host.Session.ViewerName == Environment.MachineName);

                    Console.WriteLine("Vídeo");
                    Thread.Sleep(1500); v.Client.TakeRate();
                    var fps = new List<double>(); var delay = new List<double>();
                    for (int i = 0; i < 30; i++) { Thread.Sleep(100); VideoStats s = v.Player.Stats(); fps.Add(s.Fps); delay.Add(s.LatencyMs); }
                    Console.WriteLine("  en movimiento: {0:0} fotogramas/s, retardo captura-pantalla {1:0.0} ms (máx {2:0.0}), {3:0.0} Mb/s, ida y vuelta {4:0.00} ms", fps.Average(), delay.Average(), delay.Max(), v.Client.TakeRate(), v.Client.Rtt);
                    Check("al menos 55 fotogramas por segundo", fps.Average() >= 55);
                    Check("retardo medio por debajo de 30 ms", delay.Average() < 30);
                    double exact = v.Player.Stats().ExactShare;
                    Check("lo que no se mueve ya es idéntico aunque el resto siga en marcha (" + (exact * 100).ToString("0") + " % de la imagen)", exact > 0.6);
                    pattern.Moving = false;
                    double same = UntilSame(v, 8000);
                    Console.WriteLine("  imagen quieta idéntica en {0:0} ms", same);
                    Check("la imagen quieta es idéntica píxel a píxel", same >= 0);
                    Thread.Sleep(500); v.Client.TakeRate(); int before = v.Count; Thread.Sleep(2000);
                    Console.WriteLine("  en reposo: {0} fotogramas en 2 s, {1:0.000} Mb/s", v.Count - before, v.Client.TakeRate());

                    Console.WriteLine("Ratón y teclado");
                    lock (inputs) inputs.Clear();
                    for (int i = 0; i < 200; i++) v.Client.MouseMove(i * 5, i * 3);
                    v.Client.MouseButton(1, true, 700, 500); v.Client.MouseButton(1, false, 700, 500);
                    v.Client.Key(0x41, 0x1E, 0, 0); v.Client.Key(0x41, 0x1E, Win32.KEY_UP, 0);
                    v.Client.Wheel(-120, 0); v.Client.Text("ñ€");
                    Until(2000, () => { lock (inputs) return inputs.Count(x => x.Type == 1) >= 6; });
                    List<Win32.INPUT> got; lock (inputs) got = inputs.ToList();
                    int down = got.FindIndex(x => x.Type == 0 && (x.Mouse.Flags & 2) != 0), up = got.FindIndex(x => x.Type == 0 && (x.Mouse.Flags & 4) != 0), key = got.FindIndex(x => x.Type == 1), wheel = got.FindIndex(x => x.Type == 0 && (x.Mouse.Flags & Win32.MOUSE_WHEEL) != 0);
                    Check("clic, tecla y rueda llegan en orden (" + got.Count(x => x.Type == 0 && (x.Mouse.Flags & 1) != 0) + " de 202 movimientos, los demás se agrupan)", down > 0 && up > down && key > up && wheel > key);
                    Check("letras que no están en el teclado", got.Any(x => x.Type == 1 && (char)x.Key.Scan == '€'));

                    // Tiempo desde que se pulsa hasta que se ve el resultado.
                    var react = new List<double>();
                    onInput = delegate(Win32.INPUT i) { if (i.Type == 0 && (i.Mouse.Flags & 2) != 0) pattern.NextScene(); };
                    for (int i = 0; i < 15; i++)
                    {
                        Thread.Sleep(350); // en calma
                        int c = v.Count; double t0 = Clock.Ms;
                        v.Client.MouseButton(1, true, 10, 10);
                        Until(1000, () => v.Count > c);
                        react.Add(v.Presented - t0);
                        v.Client.MouseButton(1, false, 10, 10);
                    }
                    var typing = new List<double>(); bool perfect = true;
                    onInput = delegate(Win32.INPUT i) { if (i.Type == 1 && (i.Key.Flags & Win32.KEY_UP) == 0) pattern.Type(); };
                    UntilSame(v, 3000);
                    v.Client.TakeRate(); double began = Clock.Ms;
                    for (int i = 0; i < 25; i++)
                    {
                        Thread.Sleep(90);
                        int c = v.Count; double t0 = Clock.Ms;
                        v.Client.Key(0x41, 0x1E, 0, 0);
                        Until(1000, () => v.Count > c);
                        typing.Add(v.Presented - t0);
                        perfect &= Same(v);
                        v.Client.Key(0x41, 0x1E, Win32.KEY_UP, 0);
                    }
                    Console.WriteLine("  escribiendo: cada letra se ve en {0:0.0} ms (máx {1:0.0}), {2:0.00} Mb/s", typing.Average(), typing.Max(), v.Client.TakeRate());
                    Check("lo escrito se ve en menos de 40 ms y ya perfecto", typing.Average() < 40 && perfect);
                    onInput = null;
                    Console.WriteLine("  del clic a verlo en pantalla (cambia toda la imagen): media {0:0.0} ms, máx {1:0.0} ms", react.Average(), react.Max());
                    Check("un clic se ve en menos de 60 ms", react.Average() < 60);

                    host.Settings.AllowControl = false; lock (inputs) inputs.Clear();
                    v.Client.MouseButton(1, true, 5, 5); v.Client.Key(0x42, 0x30, 0, 0); Thread.Sleep(200);
                    lock (inputs) Check("sin permiso de control no llega nada", inputs.Count == 0);
                    host.Settings.AllowControl = true;

                    Console.WriteLine("Cortes");
                    v.Client.Key(0x10, 0x2A, 0, 0); v.Client.MouseButton(1, true, 5, 5); Thread.Sleep(150);
                    lock (inputs) inputs.Clear();
                    quiet = true;
                    t = Clock.Ms; link.Cortar();
                    Until(3000, () => !v.Active);
                    Check("vuelve solo tras un corte", v.WaitActive(8000));
                    Console.WriteLine("  recuperada en {0:0} ms", Clock.Ms - t);
                    lock (inputs) Check("se sueltan las teclas y botones que quedaron pulsados", inputs.Any(x => x.Type == 1 && (x.Key.Flags & Win32.KEY_UP) != 0) && inputs.Any(x => x.Type == 0 && (x.Mouse.Flags & 4) != 0));
                    Until(3000, () => v.Player.Stats().Fps > 0);
                    pattern.NextScene();
                    double again = UntilSame(v, 8000);
                    Check("la imagen vuelve a ser idéntica (" + again.ToString("0") + " ms)", again >= 0);

                    t = Clock.Ms; link.Bloqueado = true; link.Cortar(); Thread.Sleep(2500);
                    Check("mientras no hay conexión, lo indica", v.Client.Phase == Phase.Reconnecting);
                    link.Bloqueado = false; double back = Clock.Ms;
                    Check("vuelve cuando el equipo reaparece", v.WaitActive(8000));
                    Console.WriteLine("  {0:0} ms después de reaparecer", Clock.Ms - back);

                    t = Clock.Ms; link.Mudo = true;
                    Check("nota una conexión muerta", Until(12000, () => !v.Active));
                    Console.WriteLine("  detectada en {0:0.0} s", (Clock.Ms - t) / 1000);
                    link.Mudo = false; link.Cortar();
                    Check("y se recupera", v.WaitActive(10000));

                    Console.WriteLine("Otro visor");
                    using (var w = new View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
                    {
                        Check("el segundo entra", w.WaitActive(8000));
                        v.WaitEnd(5000);
                        Check("el primero termina y no insiste: " + v.Client.Detail, v.Client.Detail.StartsWith("Otro visor"));
                        host.Session.End(ByeReason.Closed);
                        w.WaitEnd(5000);
                        Check("el equipo puede cortar: " + w.Client.Detail, w.Client.Detail.StartsWith("Han terminado"));
                    }
                    Check("el equipo queda libre", Until(5000, () => host.Session == null));
                }
            }
        }

        /// <summary>Del clic a la pantalla nueva, en calma y sin nada mas.</summary>
        static void Reaction()
        {
            using (HostServer host = NewHost("reaccion", null))
            using (var v = new View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
            {
                quiet = true;
                Check("conecta", v.WaitActive(8000) && Until(4000, () => v.Count > 0));
                onInput = delegate(Win32.INPUT i) { if (i.Type == 0 && (i.Mouse.Flags & 2) != 0) pattern.NextScene(); };
                var react = new List<double>();
                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(350);
                    int c = v.Count; double t0 = Clock.Ms;
                    v.Client.MouseButton(1, true, 10, 10);
                    Until(1000, () => v.Count > c);
                    react.Add(v.Presented - t0);
                    if (ScreenSender.Trace != null) ScreenSender.Trace("visto en " + react[i].ToString("0.0") + " ms");
                }
                Console.WriteLine("  del clic a la pantalla nueva: media {0:0.0} ms, máx {1:0.0} ms", react.Average(), react.Max());
            }
        }

        /// <summary>
        /// La pantalla de verdad de este equipo, con un visor en el mismo proceso. No se guarda ni se ensena: solo se
        /// compara, con numeros, con lo que da una captura directa de Windows.
        /// </summary>
        static void Real()
        {
            ScreenSender.TestSource = null;
            using (HostServer host = NewHost("real", null))
            using (var v = new View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
            {
                Check("conecta y llega la imagen", v.WaitActive(10000) && Until(8000, () => v.Count > 0));
                Check("reconoce el escritorio normal", v.Client.Status == HostStatus.Normal || v.Client.Status == HostStatus.ControlDenied);
                int w = Win32.GetSystemMetrics(0), h = Win32.GetSystemMetrics(1);
                Until(3000, () => v.Player.Stats().Width == w);
                VideoStats s = v.Player.Stats();
                Check("tamaño real de la pantalla: " + s.Width + " x " + s.Height, s.Width == w && s.Height == h);
                Thread.Sleep(2500);
                double best = 0, exact = 0, delay = 0; int frames = v.Count;
                for (int i = 0; i < 20 && best < 0.999; i++)
                {
                    byte[] a = Screen(w, h), b = v.Player.Snapshot();
                    if (b != null && b.Length == a.Length)
                    {
                        int same = 0;
                        for (int p = 0; p < a.Length; p += 4) if (a[p] == b[p] && a[p + 1] == b[p + 1] && a[p + 2] == b[p + 2]) same++;
                        best = Math.Max(best, same * 4.0 / a.Length);
                    }
                    s = v.Player.Stats(); exact = Math.Max(exact, s.ExactShare); if (s.LatencyMs > 0) delay = s.LatencyMs;
                    Thread.Sleep(150);
                }
                Console.WriteLine("  {0}, {1}: {2:0.0} % de los píxeles iguales a una captura directa, {3:0} % confirmado como exacto, retardo {4:0.0} ms, {5:0.0} Mb/s", s.Encoder, s.Decoder, best * 100, exact * 100, delay, v.Client.TakeRate());
                Check("el visor ve lo mismo que hay en la pantalla", best > 0.95);
                using (var b = new VentanaQueCambia())
                {
                    Thread.Sleep(600);
                    var total = new List<double>(); var way = new List<double>();
                    for (int i = 0; i < 24; i++)
                    {
                        Thread.Sleep(280 + i * 7 % 40);
                        int c = v.Count; double t0 = Clock.Ms;
                        b.Change();
                        Until(1000, () => v.Count > c);
                        total.Add(v.Presented - t0);
                        Thread.Sleep(20); way.Add(v.Player.Stats().LatencyMs);
                    }
                    total.Sort(); way.Sort();
                    Console.WriteLine("  una ventana cambia entera: se ve en el visor {0:0.0} ms después (mediana; máx {1:0.0}); de la captura a la pantalla {2:0.0} ms (máx {3:0.0})", total[12], total[23], way[12], way[23]);
                    Check("el camino completo por la pantalla real es rápido", total[12] < 80);
                }
            }
        }

        /// <summary>Ventana propia, en una esquina y sin quitar el foco a nadie, que cambia entera cuando se le pide.</summary>
        sealed class VentanaQueCambia : IDisposable
        {
            sealed class Tranquila : System.Windows.Forms.Form
            {
                protected override bool ShowWithoutActivation { get { return true; } }
                protected override System.Windows.Forms.CreateParams CreateParams { get { System.Windows.Forms.CreateParams p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80 | 8; return p; } }
                public Tranquila() { SetStyle(System.Windows.Forms.ControlStyles.AllPaintingInWmPaint | System.Windows.Forms.ControlStyles.UserPaint | System.Windows.Forms.ControlStyles.OptimizedDoubleBuffer, true); }
            }
            Tranquila f; int seed;
            readonly Thread thread;
            public VentanaQueCambia()
            {
                var ready = new ManualResetEvent(false);
                thread = new Thread(delegate()
                {
                    f = new Tranquila(); f.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None; f.ShowInTaskbar = false; f.StartPosition = System.Windows.Forms.FormStartPosition.Manual;
                    System.Drawing.Rectangle area = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                    f.Bounds = new System.Drawing.Rectangle(area.Right - 1000, area.Bottom - 760, 960, 720);
                    f.Paint += delegate(object s, System.Windows.Forms.PaintEventArgs e)
                    {
                        var r = new Random(seed); e.Graphics.Clear(System.Drawing.Color.White);
                        using (var font = new System.Drawing.Font("Consolas", 9))
                            for (int y = 8; y < f.Height; y += 24) { var t = new char[90]; for (int i = 0; i < t.Length; i++) t[i] = (char)(r.Next(6) == 0 ? 32 : r.Next(97, 123)); e.Graphics.DrawString(new string(t), font, System.Drawing.Brushes.Black, 8, y); }
                    };
                    f.Shown += delegate { ready.Set(); };
                    System.Windows.Forms.Application.Run(f);
                });
                thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start(); ready.WaitOne(5000);
            }
            public void Change() { f.BeginInvoke(new Action(delegate { seed++; f.Invalidate(); f.Update(); })); }
            public void Dispose() { f.BeginInvoke(new Action(delegate { f.Close(); })); thread.Join(3000); }
        }

        static byte[] Screen(int w, int h)
        {
            using (var b = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(b)) g.CopyFromScreen(0, 0, 0, 0, new System.Drawing.Size(w, h));
                System.Drawing.Imaging.BitmapData d = b.LockBits(new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, b.PixelFormat);
                var px = new byte[w * h * 4];
                for (int y = 0; y < h; y++) System.Runtime.InteropServices.Marshal.Copy(d.Scan0 + y * d.Stride, px, y * w * 4, w * 4);
                b.UnlockBits(d);
                return px;
            }
        }

        // ------------------------------------------------------------ acceso

        public static void Access()
        {
            Console.WriteLine("Acceso");
            using (HostServer host = NewHost("acceso", s => s.SetPermanentPassword("Clave larga 2026")))
            {
                string at = "127.0.0.1:" + host.Port;
                using (var v = new View(at, "Clave larga 2026", null)) Check("contraseña permanente", v.WaitActive(8000));
                host.Settings.AskFirst = true;
                host.Approver = s => { Thread.Sleep(300); return true; };
                using (var v = new View(at, host.TemporaryPassword, null))
                {
                    Check("espera el permiso", Until(5000, () => v.Client.Phase == Phase.Waiting));
                    Check("y entra al aceptarlo", v.WaitActive(5000));
                }
                host.Approver = s => false;
                using (var v = new View(at, host.TemporaryPassword, null)) Check("rechazado: " + (v.WaitEnd(8000) ? v.Client.Detail : "?"), v.Client.Detail.StartsWith("En el otro equipo no"));
                host.Settings.AskFirst = false;

                string old = host.TemporaryPassword;
                using (var link = new EnlaceLento(host.Port, 0, 0))
                using (var v = new View("127.0.0.1:" + link.Port, old, null))
                {
                    v.WaitActive(8000);
                    host.Renew();
                    Thread.Sleep(200);
                    Check("cambiar la contraseña no corta la sesión", v.Active && old != host.TemporaryPassword);
                    link.Cortar();
                    Check("pero no deja volver con la antigua: " + (v.WaitEnd(8000) ? v.Client.Detail : "?"), v.Client.PasswordRejected);
                }
                string message = "";
                for (int i = 0; i < 6; i++)
                    using (var v = new View(at, "incorrecta" + i, null)) { v.WaitEnd(8000); message = v.Client.Detail; if (i == 0) Check("contraseña incorrecta: " + message, v.Client.PasswordRejected); }
                Check("bloqueo tras varios fallos: " + message, message.Contains("Demasiados"));
                using (var v = new View(at, host.TemporaryPassword, null)) Check("durante el bloqueo no entra ni con la buena", v.WaitEnd(8000) && !v.Client.PasswordRejected);

                using (var v = new View("127.0.0.1:1", "x", null)) Check("puerto cerrado: " + (v.WaitEnd(12000) ? v.Client.Detail : "?"), v.Client.Detail.StartsWith("El equipo responde"));
                using (var v = new View("no-existe.invalid", "x", null)) Check("nombre inexistente: " + (v.WaitEnd(15000) ? v.Client.Detail : "?"), v.Client.Detail.StartsWith("No se encuentra"));
                using (var v = new View("", "x", null)) Check("dirección vacía: " + (v.WaitEnd(5000) ? v.Client.Detail : "?"), v.Client.Detail.StartsWith("Escribe"));
                using (var v = new View("1234 5678", "x", null)) Check("número incompleto: " + (v.WaitEnd(5000) ? v.Client.Detail : "?"), v.Client.Detail.Contains("9 cifras"));
            }
        }

        // ------------------------------------------------------------ conexiones lentas

        public static void Slow(string[] args)
        {
            // Mb/s, retardo en un sentido
            var all = new List<double[]> { new[] { 50.0, 10 }, new[] { 20.0, 20 }, new[] { 6.0, 30 }, new[] { 2.0, 40 }, new[] { 0.7, 60 } };
            if (args.Length > 0) all = args.Select(a => a.Split('/').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray()).ToList();
            foreach (double[] k in all)
            {
                using (HostServer host = NewHost("lenta" + k[0], null))
                using (var link = new EnlaceLento(host.Port, k[0], k[1]))
                using (var v = new View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
                {
                    double t = Clock.Ms;
                    if (!v.WaitActive(15000)) { Check(k[0] + " Mb/s: conecta", false); Console.WriteLine("  " + v.Client.Detail); continue; }
                    Until(20000, () => v.Count > 0);
                    double first = Clock.Ms - t;
                    Thread.Sleep(4000); v.Client.TakeRate();
                    var fps = new List<double>(); var delay = new List<double>(); var rtt = new List<double>();
                    v.Client.ResetRtt();
                    for (int i = 0; i < 40; i++) { Thread.Sleep(100); VideoStats s = v.Player.Stats(); fps.Add(s.Fps); if (s.LatencyMs > 0) delay.Add(s.LatencyMs); rtt.Add(v.Client.Rtt); }
                    double rate = v.Client.TakeRate();
                    // La captura se detiene un momento y despues cambia toda la pantalla (texto nuevo).
                    pattern.Moving = false;
                    double still = UntilSame(v, 40000);
                    int c = v.Count; t = Clock.Ms;
                    pattern.NextScene();
                    Until(5000, () => v.Count > c);
                    double change = v.Presented - t, exact = UntilSame(v, 60000);
                    Console.WriteLine("{0,5} Mb/s, {1} ms: imagen en {2:0} ms · {3:0} f/s, retardo {4:0} ms (máx {5:0}), usa {6:0.0} Mb/s, órdenes {7:0} ms · al parar, idéntica en {8:0.0} s · pantalla nueva en {9:0} ms, idéntica en {10:0.0} s",
                        k[0], k[1], first, fps.Average(), delay.Count > 0 ? delay.Average() : -1, delay.Count > 0 ? delay.Max() : -1, rate, rtt.Average(), still / 1000, change, exact / 1000);
                    Check(k[0] + " Mb/s: fluido y sin colas", fps.Average() >= (k[0] >= 6 ? 40 : k[0] >= 2 ? 20 : 8) && delay.Count > 0 && delay.Average() < k[1] + (k[0] >= 6 ? 70 : k[0] >= 2 ? 120 : 300) && still >= 0 && exact >= 0);
                }
            }
        }

        /// <summary>Una pagina con texto y fotos que se desplaza a toda pantalla: lo mas pesado del uso normal.</summary>
        public static void Scrolling(string[] args)
        {
            var all = new List<double[]> { new[] { 0.0, 0 }, new[] { 50.0, 10 }, new[] { 20.0, 20 }, new[] { 6.0, 30 }, new[] { 2.0, 40 } };
            if (args.Length > 0) all = args.Select(a => a.Split('/').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray()).ToList();
            quiet = true;
            foreach (double[] k in all)
            {
                using (HostServer host = NewHost("desplazar" + k[0], null))
                using (var link = new EnlaceLento(host.Port, k[0], k[1]))
                using (var v = new View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
                {
                    string name = k[0] == 0 ? "sin límite" : k[0] + " Mb/s, " + k[1] + " ms";
                    if (!v.WaitActive(15000) || !Until(20000, () => v.Count > 0) || UntilSame(v, 40000) < 0) { Check(name + ": conecta", false); continue; }
                    v.Client.TakeRate(); v.Client.ResetRtt();
                    pattern.Scroll = 17;
                    var fps = new List<double>(); var delay = new List<double>(); var rtt = new List<double>();
                    for (int i = 0; i < 40; i++) { Thread.Sleep(100); VideoStats s = v.Player.Stats(); if (i >= 10) fps.Add(s.Fps); if (s.LatencyMs > 0) delay.Add(s.LatencyMs); rtt.Add(v.Client.Rtt); }
                    double rate = v.Client.TakeRate();
                    pattern.Scroll = 0;
                    double exact = UntilSame(v, 60000);
                    Console.WriteLine("{0}: {1:0} f/s, retardo {2:0} ms (máx {3:0}), usa {4:0.0} Mb/s, órdenes {5:0} ms · al parar, idéntica en {6:0.0} s", name, fps.Average(), delay.Average(), delay.Max(), rate, rtt.Average(), exact / 1000);
                    Check(name + ": se puede leer mientras se mueve", fps.Average() >= (k[0] == 0 ? 50 : k[0] >= 20 ? 30 : k[0] >= 6 ? 15 : 6) && exact >= 0);
                }
            }
        }

        /// <summary>Movimiento continuo a pantalla completa durante mucho rato: el retardo no debe ir creciendo.</summary>
        public static void Lasting(string[] args)
        {
            double[] k = (args.Length > 0 ? args[0] : "2/40").Split('/').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            int seconds = args.Length > 1 ? int.Parse(args[1]) : 50;
            quiet = true;
            using (HostServer host = NewHost("larga" + k[0], null))
            using (var link = new EnlaceLento(host.Port, k[0], k[1]))
            using (var v = new View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                Check("conecta", v.WaitActive(15000) && Until(20000, () => v.Count > 0) && UntilSame(v, 40000) >= 0);
                v.Client.TakeRate(); v.Client.ResetRtt(); pattern.Scroll = 17;
                var means = new List<double>(); var line = new List<string>();
                for (int s = 0; s < seconds / 5; s++)
                {
                    var fps = new List<double>(); var delay = new List<double>(); double worst = 0;
                    for (int i = 0; i < 50; i++) { Thread.Sleep(100); VideoStats x = v.Player.Stats(); fps.Add(x.Fps); if (x.LatencyMs > 0) { delay.Add(x.LatencyMs); worst = Math.Max(worst, x.LatencyMs); } }
                    means.Add(delay.Count > 0 ? delay.Average() : 9999);
                    line.Add(string.Format("{0:0} ms/{1:0} f/s/orden {2:0} ms", means[s], fps.Average(), v.Client.Rtt));
                }
                Console.WriteLine("  {0} Mb/s, {1} ms, cada 5 s: {2}", k[0], k[1], string.Join(" · ", line));
                pattern.Scroll = 0;
                Check("el retardo no crece (" + means.Skip(2).Max().ToString("0") + " ms como mucho)", means.Skip(2).Max() < k[1] + (k[0] >= 6 ? 90 : k[0] >= 2 ? 150 : 300));
                Check("y al parar queda idéntica", UntilSame(v, 60000) >= 0);
            }
        }

        /// <summary>La conexion empeora y mejora de golpe durante la sesion.</summary>
        public static void Changing()
        {
            using (HostServer host = NewHost("variable", null))
            using (var link = new EnlaceLento(host.Port, 40, 15))
            using (var v = new View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                Check("conecta", v.WaitActive(10000));
                foreach (double m in new[] { 40.0, 3, 40 })
                {
                    link.Mbps = m;
                    double worst = 0, sum = 0; int n = 0; double at = Clock.Ms, settled = -1;
                    for (int i = 0; i < 80; i++)
                    {
                        Thread.Sleep(100);
                        VideoStats s = v.Player.Stats();
                        worst = Math.Max(worst, s.LatencyMs);
                        if (i >= 50) { sum += s.LatencyMs; n++; }
                        if (s.LatencyMs > 0 && s.LatencyMs < 120) { if (settled < 0) settled = Clock.Ms - at; } else settled = -1;
                    }
                    Console.WriteLine("  pasa a {0} Mb/s: peor retardo {1:0} ms, estable en {2:0.0} s, después {3:0} ms y {4} f/s", m, worst, settled / 1000, sum / n, v.Player.Stats().Fps);
                    Check("se adapta a " + m + " Mb/s", settled >= 0 && sum / n < 130);
                }
            }
        }

        public static int Run(string[] args)
        {
            string what = args.Length > 0 ? args[0] : "basica";
            if (args.Contains("traza")) { double t0 = Clock.Ms; ScreenSender.Trace = s => Console.WriteLine("      {0,8:0.0}  {1}", Clock.Ms - t0, s); args = args.Where(a => a != "traza").ToArray(); }
            if (args.Contains("grande")) { width = 2560; height = 1600; }
            Prepare();
            try
            {
                switch (what)
                {
                    case "basica": Basic(); break;
                    case "acceso": Access(); break;
                    case "reaccion": Reaction(); break;
                    case "real": Real(); break;
                    case "lenta": Slow(args.Skip(1).Where(a => a != "grande").ToArray()); break;
                    case "variable": Changing(); break;
                    case "larga": Lasting(args.Skip(1).ToArray()); break;
                    case "desplazar": Scrolling(args.Skip(1).Where(a => a != "grande").ToArray()); break;
                    case "archivos": PruebaArchivos.Run(); break;
                    case "cortes-enviar": PruebaArchivos.Cuts(true); break;
                    case "cortes-traer": PruebaArchivos.Cuts(false); break;
                    case "copias": PruebaArchivos.Only(); break;
                    case "carga": PruebaArchivos.Load(); break;
                    case "audio": PruebaAudio.Run(); break;
                    case "rele": PruebaRele.Run(args.Skip(1).ToArray()); break;
                    case "numero": PruebaNumero.Run(); break;
                    case "router": PruebaRouter.Run(); break;
                    case "codificador": PruebaCodificador.Run(args.Skip(1).ToArray()); break;
                    case "fallos": PruebaCodificador.Faults(); break;
                    case "equipo":
                        if (args.Length > 2) PruebaCodificador.Use(args.Contains("solo") ? Manera.NoArranca : (Manera?)null, new[] { (Manera)Enum.Parse(typeof(Manera), args[2]) });
                        PruebaVersiones.Host(args[1]); break;
                    case "visor": if (args.Contains("averiado")) PruebaVersiones.Broken(args[1]); else PruebaVersiones.Viewer(args[1], args.Contains("fallo")); break;
                    default: Console.WriteLine("sesion basica|acceso|lenta [mbps/ms ...]|variable [grande]"); return 2;
                }
            }
            finally { CleanUp(); }
            return PruebaRed.Finish();
        }
    }
}
