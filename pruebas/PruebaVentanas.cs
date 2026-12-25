// Ventanas reales, manejadas por codigo en un escritorio de Windows aparte: ni se ven ni quitan el foco al usuario.
// Guarda una imagen de cada una en la carpeta indicada.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Puente.App;
using Puente.Host;
using Puente.Native;
using Puente.Net;
using Puente.Service;
using Puente.Shared;
using Puente.UI;
using Puente.Video;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaVentanas
    {
        static string images;
        static Application app;

        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        /// <summary>Todas las ventanas, o solo una parte: principal, internet, sesion o copias. Con guia, la imagen de su portada.</summary>
        public static int Inside(string folder, string part)
        {
            images = Path.GetFullPath(folder); Directory.CreateDirectory(images);
            PruebaSesion.Prepare();
            var t = new Thread(delegate()
            {
                app = new Application(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e) { Console.WriteLine("EXCEPCIÓN: " + e.Exception); Check("sin errores en las ventanas", false); e.Handled = true; };
                app.Dispatcher.BeginInvoke(new Action(delegate
                {
                    try { All(part); }
                    catch (Exception e) { Console.WriteLine("EXCEPCIÓN: " + e); Check("la prueba termina", false); }
                    app.Shutdown();
                }));
                app.Run();
            });
            t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
            PruebaSesion.CleanUp();
            return PruebaRed.Finish();
        }

        // ------------------------------------------------------------ en el escritorio de verdad

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, int flags);

        /// <summary>
        /// Comprueba que la imagen de la tarjeta grafica se ve dentro de la ventana. Eso solo ocurre en el escritorio visible,
        /// asi que asoma unos segundos por el borde derecho, sin quitar el foco, y se fotografia unicamente a si misma.
        /// </summary>
        public static int Visible(string png)
        {
            PruebaSesion.Prepare();
            var t = new Thread(delegate()
            {
                app = new Application(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                app.Dispatcher.BeginInvoke(new Action(delegate
                {
                    try { Peek(png); }
                    catch (Exception e) { Console.WriteLine("EXCEPCIÓN: " + e); Check("la prueba termina", false); }
                    app.Shutdown();
                }));
                app.Run();
            });
            t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
            PruebaSesion.CleanUp();
            return PruebaRed.Finish();
        }

        static void Peek(string png)
        {
            Settings s = Settings.Load(Path.Combine(PruebaSesion.Folder, "visor"), false);
            s.Port = 0; s.Discoverable = false; s.Audio = false; s.Clipboard = false; s.AccessEnabled = false;
            Ui.ApplyTheme("claro");
            var shell = new Shell(app, s, AddressBook.Load(s.Folder)); shell.OpenAccess();
            using (HostServer host = PruebaSesion.NewHost("equipo", x => { x.AllowAudio = false; }))
            {
                var h = new SavedHost(); h.Address = "127.0.0.1:" + host.Port; h.Password = s.Protect(host.TemporaryPassword);
                var w = new SessionWindow(shell, h);
                typeof(SessionWindow).GetField("sized", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(w, true);
                w.ShowActivated = false; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Width = 700; w.Height = 460; w.Left = SystemParameters.WorkArea.Right - 60; w.Top = SystemParameters.WorkArea.Bottom - 200;
                w.Show();
                Check("se conecta", Wait(8000, () => w.Client != null && w.Client.Phase == Phase.Active && w.Surface.Visibility == Visibility.Visible && w.Surface.Player.Stats().Fps > 0));
                Pump(1200);
                Console.WriteLine("  {0} imágenes por segundo, retardo {1:0.0} ms", w.Surface.Player.Stats().Fps, w.Surface.Player.Stats().LatencyMs);
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                RECT r; Win32.GetClientRect(hwnd, out r);
                using (var b = new System.Drawing.Bitmap(r.Width, r.Height))
                {
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(b)) { IntPtr dc = g.GetHdc(); PrintWindow(hwnd, dc, 3); g.ReleaseHdc(dc); }
                    b.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                    // Con el patron de prueba hay muchos colores; si la imagen no se viera, la zona seria de un solo color.
                    var seen = new HashSet<int>();
                    for (int y = r.Height / 3; y < r.Height; y += 7) for (int x = 0; x < r.Width; x += 7) seen.Add(b.GetPixel(x, y).ToArgb());
                    Check("la imagen se ve dentro de la ventana (" + seen.Count + " colores)", seen.Count > 200);
                }
                w.Close(); Wait(5000, () => !w.IsLoaded);
                Pump(300);
            }
            Hook();
            // Icono junto al reloj: aparece y desaparece sin dejar rastro.
            typeof(Shell).GetMethod("CreateTray", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(shell, null);
            Pump(700);
            var tray = (System.Windows.Forms.NotifyIcon)typeof(Shell).GetField("tray", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(shell);
            Check("icono junto al reloj: " + tray.Text, tray.Visible && tray.Icon != null);
            shell.Exit(); Pump(400);
        }

        sealed class Sink : IKeySink
        {
            public int Count; public string Got = "";
            public void Key(int vk, int scan, int flags, int locks) { Count++; Got += ((flags & 2) != 0 ? "-" : "+") + vk.ToString("X2"); }
            public void Text(string s) { }
            public void ReleaseKeys() { }
            public void Local(LocalKey k) { }
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct LastInput { public int Size, Time; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput l);

        // El gancho de teclado de verdad, con una tecla que no existe y solo si nadie esta usando el equipo: dura un instante.
        static void Hook()
        {
            var l = new LastInput(); l.Size = 8; GetLastInputInfo(ref l);
            if (Environment.TickCount - l.Time < 4000) { Console.WriteLine("  (gancho de teclado no probado: hay alguien usando el equipo)"); return; }
            var sink = new Sink(); var t = new KeyTranslator(sink); t.Begin(0);
            KeyboardHook.Capture(t);
            if (Wait(1000, () => KeyboardHook.Installed))
            {
                var down = new Win32.INPUT(); down.Type = 1; down.Key.Vk = 0xE8; var up = down; up.Key.Flags = Win32.KEY_UP;
                Win32.SendInput(2, new[] { down, up }, System.Runtime.InteropServices.Marshal.SizeOf(typeof(Win32.INPUT)));
                Wait(600, () => sink.Count >= 2);
            }
            KeyboardHook.Release(t);
            Check("el gancho recoge las teclas antes que Windows (" + sink.Got + ")", sink.Got == "+E8-E8");
        }

        // ------------------------------------------------------------ ayudas

        static bool Wait(int ms, Func<bool> f)
        {
            double limit = Clock.Ms + ms;
            while (!f())
            {
                if (Clock.Ms > limit) return false;
                Pump(20);
            }
            return true;
        }
        static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, app.Dispatcher); timer.Interval = TimeSpan.FromMilliseconds(ms);
            timer.Tick += delegate { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        static T Get<T>(Window w, string name) where T : class { return ((FrameworkElement)w.Content).Get<T>(name); }
        static void Click(ButtonBase b)
        {
            var toggle = b as CheckBox;
            if (toggle != null) toggle.IsChecked = toggle.IsChecked != true;
            b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, b));
        }
        static void Click(Window w, string name) { Click(Get<Button>(w, name)); }

        static IEnumerable<DependencyObject> Tree(DependencyObject d)
        {
            yield return d;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) foreach (DependencyObject c in Tree(VisualTreeHelper.GetChild(d, i))) yield return c;
        }
        static Button ButtonWith(Window w, string text) { return Tree(w).OfType<Button>().FirstOrDefault(b => (b.Content as string) == text); }
        static List<string> Texts(DependencyObject d) { return Tree(d).OfType<TextBlock>().Select(t => new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text).ToList(); }

        /// <summary>Guarda una imagen de una ventana. La zona de video la pinta la tarjeta grafica aparte: se anade encima.</summary>
        static void Shot(Window w, string name)
        {
            Pump(120);
            w.UpdateLayout();
            Save(w, w.ActualWidth, w.ActualHeight, name, w as SessionWindow);
        }
        static void Shot(FrameworkElement e, string name)
        {
            var holder = new Border(); holder.Padding = new Thickness(14); holder.SetResourceReference(Border.BackgroundProperty, "Bg");
            var p = e.Parent as Popup; if (p != null) p.Child = null;
            var menu = e as ContextMenu;
            if (menu == null) holder.Child = e;
            FrameworkElement x = menu == null ? (FrameworkElement)holder : menu;
            x.Measure(new Size(2000, 2000)); x.Arrange(new Rect(x.DesiredSize)); x.UpdateLayout();
            Save(x, x.DesiredSize.Width, x.DesiredSize.Height, name, null);
            holder.Child = null;
            if (p != null) p.Child = e;
        }
        static void Save(Visual v, double w, double h, string name, SessionWindow session, double k = 1.5)
        {
            var d = new DrawingVisual();
            using (DrawingContext c = d.RenderOpen())
            {
                c.DrawRectangle(Ui.Brush("Bg"), null, new Rect(0, 0, w, h));
            }
            var r = new RenderTargetBitmap((int)(w * k), (int)(h * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
            r.Render(d); r.Render(v);
            if (session != null && session.Surface.Visibility == Visibility.Visible)
            {
                VideoPlayer p = session.Surface.Player; byte[] px = null;
                Util.Start("Imagen", ThreadPriority.Normal, delegate { px = p.Snapshot(); }).Join(3000); // los objetos graficos no se tocan desde el hilo de las ventanas
                if (px != null)
                {
                    var b = BitmapSource.Create(p.DesktopWidth, p.DesktopHeight, 96, 96, PixelFormats.Bgr32, null, px, p.DesktopWidth * 4);
                    Rect area = session.Surface.TransformToAncestor(session).TransformBounds(new Rect(0, 0, session.Surface.ActualWidth, session.Surface.ActualHeight));
                    double s = Math.Min(area.Width / b.Width, area.Height / b.Height);
                    using (DrawingContext c = d.RenderOpen()) c.DrawImage(b, new Rect(area.X + (area.Width - b.Width * s) / 2, area.Y + (area.Height - b.Height * s) / 2, b.Width * s, b.Height * s));
                    r.Render(d);
                }
            }
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(r));
            using (FileStream f = File.Create(Path.Combine(images, name + ".png"))) png.Save(f);
        }

        /// <summary>Cuando se abra un dialogo, ejecuta la accion con el. Hay que llamarlo antes de abrirlo.</summary>
        static void OnDialog(Action<Window> act)
        {
            var before = new HashSet<Window>(app.Windows.Cast<Window>());
            var timer = new DispatcherTimer(); timer.Interval = TimeSpan.FromMilliseconds(60); double limit = Clock.Ms + 5000;
            timer.Tick += delegate
            {
                Window d = app.Windows.Cast<Window>().FirstOrDefault(x => !before.Contains(x) && x.IsVisible && x.IsLoaded);
                if (d == null && Clock.Ms < limit) return;
                timer.Stop();
                if (d == null) Check("se abre el diálogo", false); else act(d);
            };
            timer.Start();
        }

        static void Theme(string t) { Ui.ApplyTheme(t); Pump(60); }

        // ------------------------------------------------------------ recorrido

        static void All(string part)
        {
            Settings s = Settings.Load(Path.Combine(PruebaSesion.Folder, "visor"), false);
            s.Port = 0; s.Discoverable = false; s.Audio = false; s.Clipboard = false; s.Theme = "claro";
            AddressBook book = AddressBook.Load(s.Folder);
            Add(book, "Sobremesa del despacho", "192.168.1.20", "AAAAAAAAAAA=", "2026-12-22T10:00:00"); book.Hosts[0].Others.Add("318640275");
            Add(book, "Portátil de Marta", "192.168.1.52", "BBBBBBBBBBA=", "2026-12-20T10:00:00");
            Add(book, "Servidor de casa", "731402986", "", "2026-12-01T10:00:00");
            var near = new List<FoundHost>();
            near.Add(Found("SOBREMESA", "192.168.1.20", "AAAAAAAAAAA=", "318640275")); near.Add(Found("SALON-TV", "192.168.1.77", "CCCCCCCCCCA=", "615208344"));
            MainWindow.TestFound = near;
            Ui.ApplyTheme("claro");

            var shell = new Shell(app, s, book);
            shell.OpenAccess(); shell.ShowMain();
            if (part == "guia") Cover(shell);
            if (part == "" || part == "principal") { Main(shell, s); ServiceViews(shell, s); SettingsPages(shell, s); }
            if (part == "" || part == "internet") { Internet(shell, s); TailscaleViews(shell, s); }
            if (part == "" || part == "sesion") { Session(shell, s, book); DialogsAndNotices(); }
            if (part == "" || part == "copias") { OnlyFiles(shell, s, book); FilesNotices(); }

            shell.Main.Hide();
            shell.Access.Dispose();
        }

        static void Add(AddressBook b, string name, string address, string tag, string used) { var h = new SavedHost(); h.Name = name; h.Address = address; h.Tag = tag; h.LastUsed = used; h.Macs.Add("00-11-22-33-44-55"); b.Hosts.Add(h); }
        static FoundHost Found(string name, string ip, string tag, string id) { var f = new FoundHost(); f.Name = name; f.Address = IPAddress.Parse(ip); f.Tag = tag; f.Id = id; f.Port = 21900; return f; }

        // La portada de la guia: la ventana principal recien estrenada, con nombres, numeros y contrasena de ejemplo.
        static void Cover(Shell shell)
        {
            MainWindow m = shell.Main; var home = (FrameworkElement)m.Content; const double W = 976, H = 624;
            using (var net = new RedSimulada())
            {
                RedSimulada.Casa casa = net.Nueva("casa"); Dht.TestEntrances = net.Publica(80, 0.6, false); Doorway.Forget(); Datagrams.TestOpen = side => net.Abrir(casa);
                shell.AccessSettingsChanged(true);
                shell.Book.Hosts.Clear(); MainWindow.TestFound.Clear();
                Add(shell.Book, "PC-SALON", "987654321", "AAAAAAAAAAA=", "2026-12-25T10:00:00"); Add(shell.Book, "PC-OFICINA", "246813579", "BBBBBBBBBBA=", "2026-12-24T10:00:00");
                MainWindow.TestFound.Add(Found("PC-SALON", "192.168.1.20", "AAAAAAAAAAA=", "987654321")); m.RefreshHosts();
                m.Width += W - home.ActualWidth; m.Height += H - home.ActualHeight;
                bool on = Wait(15000, () => Get<TextBlock>(m, "IdNote").Text == "Funciona en esta red y desde Internet." && !Get<Button>(m, "IdLink").IsVisible);
                System.Windows.Input.FocusManager.SetFocusedElement(System.Windows.Input.FocusManager.GetFocusScope(Get<TextBox>(m, "To")), null); System.Windows.Input.Keyboard.ClearFocus(); Pump(400);
                Get<TextBlock>(m, "Computer").Text = "MI-PC"; Get<TextBlock>(m, "Id").Text = "123 456 789"; Get<TextBlock>(m, "Password").Text = "abcd 2345"; Get<TextBlock>(m, "Address").Text = "192.168.1.8";
                m.UpdateLayout(); Check(string.Format("portada de {0} x {1}", home.ActualWidth, home.ActualHeight), on && home.ActualWidth == W && home.ActualHeight == H);
                Save(home, W, H, "portada", null, 2);
            }
            Datagrams.TestOpen = null; Dht.TestEntrances = null; Doorway.Forget();
        }

        static void Main(Shell shell, Settings s)
        {
            Console.WriteLine("Ventana principal");
            shell.ShowMain();
            MainWindow m = shell.Main;
            Check("se abre y está lista", Wait(4000, () => Get<TextBlock>(m, "StateText").Text.StartsWith("Listo")));
            Check("enseña los equipos guardados y los de la red sin repetirlos", Get<WrapPanel>(m, "Saved").Children.Count == 3 && Get<WrapPanel>(m, "Found").Children.Count == 1);
            SavedHost marta = shell.Book.Hosts.Find(x => x.Name == "Portátil de Marta");
            MainWindow.TestFound.Add(Found("PORTATIL", "192.168.1.60", marta.Tag, "904417263"));
            marta.Address = "100.72.4.9"; m.RefreshHosts(); bool kept = marta.Address == "100.72.4.9";
            marta.Address = "192.168.1.52"; m.RefreshHosts();
            Check("si cambia de dirección en casa la actualiza, pero no pisa la de Tailscale", kept && marta.Address == "192.168.1.60");
            MainWindow.TestFound[2] = Found("PORTATIL", "100.72.4.9", marta.Tag, "904417263"); m.RefreshHosts();
            Check("ni cambia la de casa por la de Tailscale", marta.Address == "192.168.1.60");
            MainWindow.TestFound.RemoveAt(2); marta.Address = "192.168.1.52"; m.RefreshHosts();
            UIElement card = Get<WrapPanel>(m, "Saved").Children[0]; m.RefreshHosts();
            Check("no rehace la lista si no ha cambiado nada", Get<WrapPanel>(m, "Saved").Children[0] == card);
            Shot(m, "principal-claro");
            Check("enseña su número nada más abrir, sin configurar nada", Get<TextBlock>(m, "Id").Text == Target.FormatId(s.DeviceId) && s.DeviceId.Length == 9 && Get<TextBlock>(m, "IdNote").Text == "Funciona en esta red, sin configurar nada." && (string)Get<Button>(m, "IdLink").Content == "Usarlo también desde Internet");
            Check("y el de los demás: los de la red y los guardados", Texts(Get<WrapPanel>(m, "Found")).Contains("615 208 344") && Texts(Get<WrapPanel>(m, "Saved")).Contains("318 640 275") && Texts(Get<WrapPanel>(m, "Saved")).Contains("731 402 986"));
            string p = Get<TextBlock>(m, "Password").Text;
            Click(m, "NewPassword");
            Check("contraseña nueva", Wait(3000, () => Get<TextBlock>(m, "Password").Text != p));

            TextBox to = Get<TextBox>(m, "To"); TextBlock error = Get<TextBlock>(m, "ToError");
            to.Text = "192.168.1.5:99999"; Click(m, "Go");
            Check("dirección mal escrita: lo explica", error.IsVisible && error.Text.Contains("puerto"));
            to.Text = "1234 5678"; Click(m, "Go");
            Check("número incompleto: dice cuántas cifras tiene", error.IsVisible && error.Text.Contains("9 cifras"));
            to.Text = Target.FormatId(s.DeviceId); Click(m, "Go");
            Check("su propio número: explica cuál hay que escribir", error.IsVisible && error.Text.Contains("este mismo equipo") && shell.Sessions.Count == 0);
            Shot(m, "principal-error");
            to.Text = "";
            Check("al corregir desaparece el aviso", !error.IsVisible);

            Click(Get<CheckBox>(m, "Enabled"));
            Wait(2000, () => Get<TextBlock>(m, "StateText").Text.StartsWith("No admite"));
            Check("sin acceso no enseña la contraseña", !Get<FrameworkElement>(m, "Data").IsVisible && !shell.Access.State.Enabled);
            Click(Get<CheckBox>(m, "Enabled"));
            Wait(2000, () => Get<TextBlock>(m, "StateText").Text.StartsWith("Listo"));
            Theme("oscuro"); Shot(m, "principal-oscuro");
            m.Width = m.MinWidth; m.Height = m.MinHeight; Shot(m, "principal-pequena");
            m.Width = 1000; m.Height = 660; Theme("claro");
            Shot(m.Menu(shell.Book.Hosts[0]), "menu-equipo");
            Check("el menú de cada equipo ofrece copiar archivos", m.Menu(shell.Book.Hosts[0]).Items.OfType<MenuItem>().Any(x => (string)x.Header == "Copiar archivos"));
            Private(m, "firewall", FirewallState.Missing); m.Refresh(); Shot(m, "principal-cortafuegos");
            Private(m, "firewall", FirewallState.Allowed); m.Refresh();
            Tailscale.TestStatus = () => PruebaRed.Status("Running", "SOBREMESA windows 100.101.1.2 si"); Tailscale.Read(); m.Refresh(); m.RefreshHosts();
            Check("con Tailscale en marcha, dice que el número vale en todos sus equipos", Get<TextBlock>(m, "IdNote").Text.Contains("tus equipos con Tailscale") && !Get<Button>(m, "IdLink").IsVisible && Get<TextBlock>(m, "NearTitle").Text == "En esta red y en Tailscale");
            Shot(m, "principal-tailscale");
            Tailscale.TestStatus = null; Tailscale.Forget(); m.Refresh(); m.RefreshHosts();
            Check("y sin él, lo de siempre", Get<Button>(m, "IdLink").IsVisible && Get<TextBlock>(m, "NearTitle").Text == "En esta red");
        }

        // Activar los numeros por Internet y Tailscale, y como se cuenta lo que pasa. La red publica es la simulada.
        static void Internet(Shell shell, Settings s)
        {
            Console.WriteLine("Por Internet");
            MainWindow m = shell.Main; TextBlock note = Get<TextBlock>(m, "IdNote"); Button link = Get<Button>(m, "IdLink");
            using (var net = new RedSimulada())
            {
                RedSimulada.Casa easy = net.Nueva("facil"), hard = net.Nueva("dificil", c => c.PuertoPorDestino = true), far = net.Nueva("lejos"), at = easy;
                Dht.TestEntrances = net.Publica(80, 0.6, false); Doorway.Forget(); Datagrams.TestOpen = side => net.Abrir(at);
                shell.AccessSettingsChanged(true);
                Check("recién estrenado se prepara solo, sin pulsar nada", s.InternetEnabled && !s.InternetChosen && Wait(2000, () => note.Text == "Funciona en esta red. Preparándolo para Internet…" && !link.IsVisible));
                Check("y ya funciona desde Internet", Wait(15000, () => note.Text == "Funciona en esta red y desde Internet." && !link.IsVisible));
                Check("al señalarlo explica qué red usa y dónde se apaga", (note.ToolTip as string ?? "").Contains("BitTorrent") && ((string)note.ToolTip).Contains("Ajustes"));
                Shot(m, "principal-estreno");
                shell.ShowSettings(1); var first = app.Windows.OfType<SettingsWindow>().First(); Click(Get<CheckBox>(first, "Internet"));
                Check("se apaga en los ajustes, y queda apuntado", !s.InternetEnabled && s.InternetChosen && !Settings.Load(s.Folder, false).InternetEnabled && Wait(2000, () => link.IsVisible && note.Text == "Funciona en esta red, sin configurar nada."));
                first.Close(); Doorway.Forget();
                OnDialog(delegate(Window d)
                {
                    Shot(d, "dialogo-internet");
                    Check("antes de activarlo explica qué red usa y qué se verá en ella", Texts(d).Exists(x => x.Contains("BitTorrent") && x.Contains("la dirección de Internet de este equipo, pero no su número")));
                    d.Close();
                });
                Click(link); Check("si después no se acepta, sigue apagado", !s.InternetEnabled);
                OnDialog(d => Click(ButtonWith(d, "Activar")));
                Click(link); Check("un clic y queda activado", s.InternetEnabled && shell.Access.State.InternetEnabled);
                Check("mientras busca la red, lo dice", Wait(2000, () => note.Text == "Funciona en esta red. Preparándolo para Internet…" && !link.IsVisible));
                Check("y cuando ya vale, también", Wait(15000, () => note.Text == "Funciona en esta red y desde Internet." && !link.IsVisible));
                Shot(m, "principal-internet");
                shell.ShowSettings(1); var w = app.Windows.OfType<SettingsWindow>().First(); TextBlock state = Get<TextBlock>(w, "InternetState"); CheckBox on = Get<CheckBox>(w, "Internet");
                Check("los ajustes lo cuentan igual", on.IsChecked == true && state.IsVisible && state.Text == "Listo: a este equipo se llega desde Internet con su número.");
                Shot(w, "ajustes-internet-activado");

                at = hard; Doorway.Forget(); Click(on); Check("al apagarlo se deja de ofrecer", !s.InternetEnabled && !shell.Access.State.InternetEnabled && !state.IsVisible);
                Click(on);
                Check("con un router difícil lo avisa, y propone Tailscale", Wait(15000, () => state.Text.Contains("cambia de puerto con cada conexión")) && Wait(2000, () => note.Text.EndsWith("el router de aquí lo pone difícil.") && (string)link.Content == "Usar también Tailscale"));
                Shot(m, "principal-internet-dificil");
                Click(on); hard.Cortada = true; Doorway.Forget(); Click(on);
                Check("si esta red no lo permite, lo explica", Wait(30000, () => state.Text.StartsWith("Desde esta red no se llega a la red pública")) && Wait(2000, () => note.Text.Contains("Desde Internet ahora no")));
                Shot(m, "principal-internet-cerrado");
                Shot(w, "ajustes-internet-cerrado"); w.Close();

                // Un numero que no esta en esta red, para quien ha apagado Internet.
                s.ChooseInternet(false); shell.AccessSettingsChanged(true); at = easy; Doorway.Forget(); Datagrams.TestOpen = side => net.Abrir(side ? far : easy);
                using (HostServer h = PruebaSesion.NewHost("lejos", x => x.InternetEnabled = true))
                {
                    Wait(15000, () => h.Internet.State == InternetHost.Phase.Ready);
                    // Solo el otro equipo recibe; este, al activarlo, tambien se deja encontrar, desde su propia casa.
                    Datagrams.TestOpen = side => net.Abrir(easy);
                    shell.Connect(h.Settings.DeviceId); SessionWindow v = shell.Sessions[0];
                    Get<PasswordBox>(v, "Secret").Password = h.TemporaryPassword; Click(v, "Enter");
                    Button advice = Get<Button>(v, "Advice");
                    Check("si el número no está en esta red, ofrece buscarlo por Internet", Wait(8000, () => advice.IsVisible && (string)advice.Content == "Buscarlo por Internet") && Get<TextBlock>(v, "PanelText").Text.EndsWith("Si está en otra red, búscalo por Internet."));
                    Shot(v, "sesion-buscar-internet");
                    OnDialog(d => Click(ButtonWith(d, "Activar")));
                    Click(advice);
                    Check("al aceptar, lo activa y entra", Wait(20000, () => v.Client != null && v.Client.Phase == Phase.Active) && s.InternetEnabled && v.Client.RouteText == "Directa por Internet");
                    Wait(3000, () => v.Surface.Player.Stats().Fps > 0); Shot(v, "sesion-internet");
                    v.Close(); Wait(5000, () => shell.Sessions.Count == 0);
                    shell.Book.Hosts.RemoveAll(x => x.Number() == h.Settings.DeviceId); shell.Book.Save();
                    // Uno guardado por su direccion, que aqui no vale, tambien con Internet apagado.
                    s.ChooseInternet(false); shell.AccessSettingsChanged(true);
                    var away = new SavedHost(); away.Name = "Portátil de Marta"; away.Address = "127.0.0.1:1"; away.Others.Add(h.Settings.DeviceId); away.Tag = h.Settings.DeviceTag; away.Password = s.Protect(h.TemporaryPassword); away.Macs.Add("00-11-22-33-44-55");
                    v = shell.Connect(away); advice = Get<Button>(v, "Advice");
                    Check("a uno guardado por su dirección también ofrece buscarlo por Internet", Wait(12000, () => advice.IsVisible && (string)advice.Content == "Buscarlo por Internet"));
                    Shot(v, "sesion-buscar-guardado");
                    OnDialog(d => Click(ButtonWith(d, "Activar"))); Click(advice);
                    Check("y así entra", Wait(20000, () => v.Client != null && v.Client.Phase == Phase.Active) && v.Client.RouteText == "Directa por Internet");
                    v.Close(); Wait(5000, () => shell.Sessions.Count == 0);
                    shell.Book.Hosts.RemoveAll(x => x.Number() == h.Settings.DeviceId); shell.Book.Save();
                    // Un numero que no tiene nadie.
                    shell.Connect("123456789"); v = shell.Sessions[0]; Get<PasswordBox>(v, "Secret").Password = "x"; Click(v, "Enter"); advice = Get<Button>(v, "Advice");
                    Check("mientras busca, dice dónde", Wait(3000, () => Get<TextBlock>(v, "PanelTitle").Text.StartsWith("Conectando") && Get<TextBlock>(v, "PanelText").Text == "Buscándolo en esta red y por Internet…")); Shot(v, "sesion-buscando");
                    Check("si tampoco está en Internet, dice qué comprobar", Wait(30000, () => Get<TextBlock>(v, "PanelTitle").Text == "No se ha podido conectar") && Get<TextBlock>(v, "PanelText").Text.Contains("no aparece ni en esta red ni por Internet") && !advice.IsVisible);
                    Shot(v, "sesion-no-aparece");
                    v.Close(); Wait(5000, () => shell.Sessions.Count == 0);
                    // Los dos routers cambian de puerto: no hay camino directo.
                    easy.PuertoPorDestino = far.PuertoPorDestino = true;
                    shell.Connect(h.Settings.DeviceId); v = shell.Sessions[0]; Get<PasswordBox>(v, "Secret").Password = h.TemporaryPassword; Click(v, "Enter"); advice = Get<Button>(v, "Advice");
                    Check("si los routers no dejan, ofrece Tailscale", Wait(40000, () => advice.IsVisible && (string)advice.Content == "Usar Tailscale…") && Get<TextBlock>(v, "PanelText").Text.Contains("los routers no dejan abrir un camino directo"));
                    Shot(v, "sesion-ofrece-tailscale");
                    Click(advice); Check("y lleva a sus ajustes", app.Windows.OfType<SettingsWindow>().Any(x => Get<FrameworkElement>(x, "Page1").IsVisible));
                    app.Windows.OfType<SettingsWindow>().First().Close(); v.Close(); Wait(5000, () => shell.Sessions.Count == 0);
                }
                s.ChooseInternet(false); shell.AccessSettingsChanged(true); m.Refresh();
            }
            Datagrams.TestOpen = null; Dht.TestEntrances = null; Doorway.Forget();
        }

        // El de verdad se prueba en PruebaTailscale: aqui, lo que se ensena en cada momento.
        static void TailscaleViews(Shell shell, Settings s)
        {
            Console.WriteLine("Tailscale dentro de Puente");
            string bin = PruebaTailscale.Bin("RedPrueba.exe"); if (!File.Exists(bin)) { Console.WriteLine("  (sin compilar para las pruebas)"); return; }
            MainWindow m = shell.Main; TextBlock note = Get<TextBlock>(m, "IdNote"); Button link = Get<Button>(m, "IdLink");
            using (var control = new PruebaTailscale.Child("servidor", bin, ""))
            {
                TailscaleNode.TestControl = "http" + control.Wait("http", 15000); string opened = null; SignIn.TestOpen = url => opened = url;
                shell.ShowSettings(1); var w = app.Windows.OfType<SettingsWindow>().First(); TextBlock state = Get<TextBlock>(w, "TailscaleState"); CheckBox on = Get<CheckBox>(w, "Tail"); Button login = Get<Button>(w, "TailLogin");
                Check("de serie está apagado", on.IsVisible && on.IsChecked == false && !state.IsVisible && !login.IsVisible);
                string old = Path.Combine(s.Folder, @"tailscale\PuenteRed.exe"); Directory.CreateDirectory(Path.GetDirectoryName(old)); File.WriteAllText(old, "de la version 1.0");
                Click(on); Check("al activarlo pide iniciar sesión", Wait(20000, () => login.IsVisible && state.Text.StartsWith("Falta iniciar sesión.")) && s.TailscaleEnabled);
                Check("y no queda el otro programa que usaban las versiones anteriores", !File.Exists(old));
                Shot(w, "ajustes-tailscale-entrar");
                Check("la ventana principal también", Wait(2000, () => (string)link.Content == "Iniciar sesión en Tailscale" && note.Text.EndsWith("falta iniciar sesión.")));
                Click(link); Check("el botón abre su página en el navegador", Wait(20000, () => opened != null && opened.StartsWith(TailscaleNode.TestControl)));
                control.Say(opened);
                Check("al iniciar sesión, listo", Wait(20000, () => state.Text == "En marcha en este equipo. Ahora no hay ningún otro con Windows encendido en tu cuenta." && !login.IsVisible));
                Shot(w, "ajustes-tailscale-listo");
                Check("y el número vale en todos los equipos de la cuenta", Wait(3000, () => note.Text == "Funciona en esta red y en tus equipos con Tailscale, estén donde estén." && !link.IsVisible));
                OnDialog(delegate(Window d) { Shot(d, "dialogo-dejar-tailscale"); d.Close(); });
                Click(on); Check("dejar de usarlo pide confirmación", on.IsChecked == true && s.TailscaleEnabled);
                OnDialog(d => Click(ButtonWith(d, "Dejar de usarlo")));
                Click(on); Check("y entonces lo apaga", !s.TailscaleEnabled && Wait(3000, () => !state.IsVisible && link.IsVisible));
                Check("y borra la identidad", Wait(20000, () => !Directory.Exists(Path.Combine(s.Folder, @"tailscale\identidad"))));
                w.Close();
            }
            SignIn.TestOpen = null; TailscaleNode.TestControl = null;
        }

        static void Private(object o, string field, object value) { o.GetType().GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(o, value); }

        sealed class FakeService : IAccess
        {
            public bool Hub;
            public AccessState State
            {
                get
                {
                    var a = new AccessState(); a.Enabled = true; a.Port = 21900; a.Password = "k7mzw4tc"; a.HasPermanent = true;
                    a.RelayEnabled = a.RelayOnline = true; a.Id = "482913770"; a.RouterEnabled = true; a.PublicAddress = "203.0.113.7"; a.InSession = true; a.Viewer = "PORTATIL-MARTA"; a.Address = "192.168.1.52";
                    a.Meeting = Hub ? "127.0.0.1:21910" : "casa.example.com"; a.MeetingKey = "x";
                    if (Hub) { a.ServerEnabled = a.ServerOn = true; a.ServerPort = 21910; a.ServerAddress = "203.0.113.7"; a.Invitation = "puente://203.0.113.7/xk4mzw7tcb2hq9pvn3srd8fg"; }
                    return a;
                }
            }
            public bool Service { get { return true; } }
            public event Action Changed { add { } remove { } }
            public void Renew() { }
            public void Disconnect() { }
            public void TailLogin() { }
            public void Dispose() { }
        }

        // Como se ve todo cuando las conexiones las atiende el servicio.
        static void ServiceViews(Shell shell, Settings s)
        {
            Console.WriteLine("Con el servicio");
            IAccess real = shell.Access;
            System.Reflection.MethodInfo set = typeof(Shell).GetProperty("Access").GetSetMethod(true);
            set.Invoke(shell, new object[] { new FakeService() });
            shell.Main.Refresh(); Shot(shell.Main, "principal-servicio");
            Check("no deja cambiar aquí lo que decide el servicio", !Get<CheckBox>(shell.Main, "Enabled").IsVisible);
            shell.ShowSettings(0);
            SettingsWindow w = app.Windows.OfType<SettingsWindow>().First();
            Shot(w, "ajustes-con-servicio");
            w.Select(1); Shot(w, "ajustes-con-servicio-internet");
            Check("ni qué servidor usa el equipo", Get<FrameworkElement>(w, "InternetNote").IsVisible && !Get<FrameworkElement>(w, "Hub").IsVisible && !Get<FrameworkElement>(w, "RelayBlock").IsVisible && Get<TextBlock>(w, "RelayState").Text.StartsWith("Conectado a tu servidor."));
            w.Close();
            Datagrams.TestOpen = side => null; s.InternetEnabled = true; s.InternetChosen = false; bool alone = shell.SearchesInternet; s.ChooseInternet(true);
            Check("si el servicio tiene apagado Internet, desde aquí solo se busca cuando alguien lo pide", !shell.Access.State.InternetEnabled && !alone && shell.SearchesInternet);
            s.InternetChosen = false; set.Invoke(shell, new object[] { real });
            Check("y sin servicio, siempre", shell.SearchesInternet); Datagrams.TestOpen = null; shell.Main.Refresh();

            var its = Settings.Load(Path.Combine(PruebaSesion.Folder, "del-servicio"), true); its.ServerEnabled = true; its.Save();
            var own = new SettingsWindow(its, new FakeService { Hub = true });
            own.Show(); Pump(200); Shot(own, "ajustes-del-servicio");
            Check("los ajustes del servicio solo tratan del acceso", Get<ListBox>(own, "Nav").Items.Count == 2);
            own.Select(1); Shot(own, "ajustes-del-servicio-internet");
            Check("también puede ser el servidor", Get<TextBox>(own, "HubCode").Text == "puente://203.0.113.7/xk4mzw7tcb2hq9pvn3srd8fg" && Get<TextBlock>(own, "HubState").Text.StartsWith("En marcha."));
            Click(Get<CheckBox>(own, "Hub"));
            Check("y dejar de serlo sin perder su número ni la clave", !Settings.Load(its.Folder, true).ServerEnabled && Settings.Load(its.Folder, true).DeviceId == its.DeviceId);
            own.Close();
        }

        static void SettingsPages(Shell shell, Settings s)
        {
            Console.WriteLine("Ajustes");
            shell.ShowSettings(0);
            Window w = app.Windows.OfType<SettingsWindow>().First();
            Shot(w, "ajustes-acceso");
            ((ScrollViewer)Get<ScrollViewer>(w, "Scroll")).ScrollToEnd(); Shot(w, "ajustes-acceso-fin");
            Click(Get<CheckBox>(w, "AllowFiles"));
            Check("un cambio se guarda al momento", !s.AllowFiles && !Settings.Load(s.Folder, false).AllowFiles);
            Click(Get<CheckBox>(w, "AllowFiles"));

            OnDialog(delegate(Window d)
            {
                List<PasswordBox> f = Tree(d).OfType<PasswordBox>().ToList();
                f[0].Password = "12345678"; f[1].Password = "12345678"; Click(ButtonWith(d, "Guardar"));
                Check("rechaza una contraseña fácil", d.IsVisible);
                Shot(d, "dialogo-contrasena");
                f[0].Password = f[1].Password = "Tres tristes tigres"; Click(ButtonWith(d, "Guardar"));
            });
            Click(w, "PermanentSet");
            Check("contraseña permanente guardada (solo su comprobante)", s.PermanentVerifier != "" && !File.ReadAllText(Path.Combine(s.Folder, "ajustes.json")).Contains("tigres"));

            w.Close();
            shell.ShowSettings(1);
            w = app.Windows.OfType<SettingsWindow>().First();
            Check("se abre por «Por Internet»", Get<FrameworkElement>(w, "Page1").IsVisible && !Get<FrameworkElement>(w, "Page0").IsVisible);
            TextBlock tail = Get<TextBlock>(w, "TailscaleState"); CheckBox own = Get<CheckBox>(w, "Tail");
            Check("ofrece los números por Internet, encendidos, y Tailscale, apagado", Get<CheckBox>(w, "Internet").IsChecked == true && own.IsVisible && own.IsChecked == false && !tail.IsVisible && !Get<TextBlock>(w, "InternetState").IsVisible);
            Shot(w, "ajustes-internet");
            Func<string, string> says = delegate(string status) { string old = tail.Text; Tailscale.TestStatus = () => status; Private(w, "tailNext", 0.0); Wait(4000, () => tail.Text != old); return tail.Text; };
            Check("si Tailscale ya está instalado y en marcha, usa ese", says(PruebaRed.Status("Running")) == "Ya tienes Tailscale instalado y en marcha en este equipo, y Puente lo usa. Ahora no hay ningún otro con Windows encendido en tu cuenta." && !own.IsVisible);
            Check("y dice qué equipos hay, una vez cada uno", says(PruebaRed.Status("Running", "SOBREMESA windows 100.101.1.2 si", "sobremesa-puente windows 100.101.1.9 si", "PORTATIL-MARTA-puente windows 100.101.1.3 si")).EndsWith("SOBREMESA, PORTATIL-MARTA."));
            Shot(w, "ajustes-internet-tailscale");
            Tailscale.TestStatus = null; Tailscale.Forget(); Private(w, "tailNext", 0.0); Check("si deja de estar en marcha, vuelve a ofrecer el suyo", Wait(5000, () => own.IsVisible));
            using (var router = new RouterFalso())
            {
                RouterPort.TestTarget = router.At;
                TextBlock state = Get<TextBlock>(w, "RouterState");
                Check("apagado de serie", !s.OpenRouter && !state.IsVisible);
                Click(Get<CheckBox>(w, "OpenRouter"));
                Check("abre el puerto en el router y dice la dirección", Wait(6000, () => state.IsVisible && state.Text.StartsWith("Abierto. Desde fuera, conecta con 203.0.113.7")));
                Check("y la enseña en la ventana principal", Wait(2000, () => Get<TextBlock>(shell.Main, "Public").IsVisible && Get<TextBlock>(shell.Main, "Public").Text.StartsWith("203.0.113.7:")));
                Shot(w, "ajustes-internet-router");
                DependencyObject up = state; while (!(up is ScrollViewer)) up = System.Windows.Media.VisualTreeHelper.GetParent(up);
                ((ScrollViewer)up).ScrollToEnd(); Pump(100); Shot(w, "ajustes-internet-final"); ((ScrollViewer)up).ScrollToTop(); Pump(50);
                Click(Get<CheckBox>(w, "OpenRouter"));
                Check("al apagarlo lo cierra", Wait(4000, () => router.Count == 0 && !Get<FrameworkElement>(shell.Main, "PublicBlock").IsVisible));
                Hub(shell, (SettingsWindow)w, s, router);
                RouterPort.TestTarget = PruebaSesion.NoRouter;
            }
            using (var relay = new RelayServer(IPAddress.Loopback, 0, "clave de prueba", Path.Combine(PruebaSesion.Folder, "rele")))
            {
                TextBox at = Get<TextBox>(w, "Relay"); PasswordBox key = Get<PasswordBox>(w, "RelayKey"); TextBlock state = Get<TextBlock>(w, "RelayState");
                Check("al poner un servidor, lo normal es dejarse encontrar en él", Get<CheckBox>(w, "RelayHost").IsChecked == true && !s.RelayEnabled);
                at.Text = "127.0.0.1:" + relay.Port; key.Password = "otra"; Click(w, "RelaySave");
                Check("servidor con la clave mal: lo dice", Wait(8000, () => state.Text == "La clave del servidor no es correcta."));
                Shot(w, "ajustes-internet-clave-mal");
                at.Text = new ServerCode("127.0.0.1:" + relay.Port, "clave de prueba").ToString(); Click(w, "RelaySave");
                Check("con el código, la dirección y la clave se ponen solas", at.Text == "127.0.0.1:" + relay.Port && key.Password == "clave de prueba");
                Check("dice que está conectado y con qué número", Wait(12000, () => state.Text.StartsWith("Conectado a tu servidor.") && state.Text.Contains(Target.FormatId(s.DeviceId))));
                Shot(w, "ajustes-internet-servidor");
                Check("y la ventana principal, que el número ya vale desde Internet", Wait(2000, () => Get<TextBlock>(shell.Main, "IdNote").Text == "Funciona en esta red y desde Internet." && !Get<Button>(shell.Main, "IdLink").IsVisible));
                at.Text = "482 913 770"; Click(w, "RelaySave");
                Check("el número de un equipo no es un servidor: lo explica", state.Text.StartsWith("Ese es el número de un equipo") && s.RelayAddress == "127.0.0.1:" + relay.Port);
                at.Text = ""; Click(w, "RelaySave");
                Check("sin servidor, deja de usarlo", s.RelayAddress == "" && s.RelayKey == "" && !s.RelayEnabled && !shell.Access.State.RelayEnabled && state.Text == "Guardado, sin servidor.");
            }
            ((SettingsWindow)w).Select(2); Shot(w, "ajustes-conectar");
            Theme("oscuro"); Shot(w, "ajustes-conectar-oscuro");
            ((SettingsWindow)w).Select(3); Shot(w, "ajustes-programa-oscuro");
            Theme("claro");
            w.Close();
        }

        static void PressEnter(TextBox t)
        {
            var e = new System.Windows.Input.KeyEventArgs(System.Windows.Input.InputManager.Current.PrimaryKeyboardDevice, PresentationSource.FromVisual(t), 0, System.Windows.Input.Key.Enter);
            e.RoutedEvent = UIElement.KeyDownEvent; t.RaiseEvent(e);
        }

        // Este PC como servidor de los demas.
        static void Hub(Shell shell, SettingsWindow w, Settings s, RouterFalso router)
        {
            TextBlock state = Get<TextBlock>(w, "HubState"), note = Get<TextBlock>(shell.Main, "IdNote"), error = Get<TextBlock>(w, "HubNameError");
            TextBox code = Get<TextBox>(w, "HubCode"), name = Get<TextBox>(w, "HubName"); CheckBox on = Get<CheckBox>(w, "Hub");
            Check("este PC no es servidor de serie", on.IsChecked == false && !s.ServerEnabled && !state.IsVisible && !code.IsVisible);
            s.ServerPort = 0; // en las pruebas, cualquiera que este libre
            Click(on);
            Check("con un clic lo es, y enseña su código", Wait(8000, () => state.IsVisible && state.Text.StartsWith("En marcha. El router ha abierto el puerto") && code.IsVisible && code.Text.StartsWith("puente://203.0.113.7:") && ServerCode.Parse(code.Text).Key == s.OwnKey()));
            Check("ya no pide otro servidor", !Get<FrameworkElement>(w, "RelayBlock").IsVisible);
            Check("y su número vale desde Internet", Wait(5000, () => note.Text == "Funciona en esta red y desde Internet."));
            Shot(w, "ajustes-servidor"); shell.Main.Refresh(); Shot(shell.Main, "principal-servidor");

            name.Text = "482913770"; PressEnter(name);
            Check("como dirección no vale el número de un equipo", error.IsVisible && s.ServerName == "");
            name.Text = "mi-casa.example.com"; PressEnter(name);
            Check("un nombre fijo sustituye a la dirección del router", !error.IsVisible && s.ServerName == "mi-casa.example.com" && code.Text.StartsWith("puente://mi-casa.example.com:"));
            string before = code.Text;
            OnDialog(delegate(Window d) { Shot(d, "dialogo-cambiar-codigo"); Click(ButtonWith(d, "Cambiar")); });
            Click(w, "HubRenew");
            Check("cambia el código", Wait(4000, () => code.Text != before && code.Text.StartsWith("puente://mi-casa.example.com:")));
            router.Forbidden = true; name.Text = ""; PressEnter(name); s.ServerEnabled = false; shell.AccessSettingsChanged(true); s.ServerEnabled = true; shell.AccessSettingsChanged(true);
            Check("si el router no deja, dice qué hacer", Wait(6000, () => state.Text.StartsWith("En marcha, pero desde Internet aún no se llega a él. El router no deja")) && !code.IsVisible);
            Check("y la ventana principal también", Wait(8000, () => note.Text == "Funciona en esta red. Desde Internet aún no se llega a tu servidor.") && (string)Get<Button>(shell.Main, "IdLink").Content == "Revisar el servidor");
            Shot(w, "ajustes-servidor-router-no"); shell.Main.Refresh(); Shot(shell.Main, "principal-servidor-router-no");
            router.Forbidden = false;
            Click(on);
            Check("al apagarlo vuelve a pedir uno", Wait(4000, () => router.Count == 0 && !state.IsVisible && !code.IsVisible && Get<FrameworkElement>(w, "RelayBlock").IsVisible) && !s.ServerEnabled && !shell.Access.State.ServerEnabled);
        }

        static void Session(Shell shell, Settings s, AddressBook book)
        {
            Console.WriteLine("Sesión");
            using (HostServer host = PruebaSesion.NewHost("equipo", x => { x.AllowAudio = false; }))
            using (var link = new EnlaceLento(host.Port, 0, 0))
            {
                shell.Connect("127.0.0.1:" + link.Port);
                SessionWindow w = shell.Sessions[0];
                Check("pide la contraseña", Wait(5000, () => Get<FrameworkElement>(w, "Form").IsVisible && w.Surface.Player != null));
                Shot(w, "sesion-contrasena");
                Get<PasswordBox>(w, "Secret").Password = "no es esta"; Click(w, "Enter");
                Check("contraseña mala: la vuelve a pedir y lo dice", Wait(8000, () => Get<TextBlock>(w, "FormError").IsVisible && Get<TextBlock>(w, "FormError").Text != ""));
                Shot(w, "sesion-contrasena-mal");
                Get<CheckBox>(w, "Remember").IsChecked = true;
                Get<PasswordBox>(w, "Secret").Password = host.TemporaryPassword; Click(w, "Enter");
                bool on = Wait(10000, () => w.Client != null && w.Client.Phase == Phase.Active && w.Surface.Visibility == Visibility.Visible && w.Surface.Player.Stats().Fps > 0);
                Check("entra y se ve la imagen", on);
                if (!on) { Console.WriteLine("  " + w.Client.Phase + ": " + w.Client.Detail); return; }
                Pump(1500);
                VideoStats v = w.Surface.Player.Stats();
                Console.WriteLine("  {0} imágenes por segundo, retardo {1:0.0} ms", v.Fps, v.LatencyMs);
                Check("fluida dentro de la ventana", v.Fps >= 50);
                double shape = w.Surface.ActualWidth / w.Surface.ActualHeight;
                Check("la ventana toma la forma de la pantalla remota", Math.Abs(shape - 1920.0 / 1080) < 0.03);
                SavedHost saved = book.Find("127.0.0.1:" + link.Port);
                Check("queda guardado con su nombre y la contraseña protegida", saved != null && saved.Name == Environment.MachineName && saved.Password != "" && !File.ReadAllText(Path.Combine(s.Folder, "equipos.json")).Contains(host.TemporaryPassword));
                Mouse(w);
                Shot(w, "sesion-claro");
                Check("lo quieto ya es idéntico al original", v.ExactShare > 0.6);
                Shot(w.InfoCard(), "sesion-detalles");
                Shot(w.ViewMenu(), "menu-ver"); Shot(w.ActionsMenu(), "menu-acciones");
                Theme("oscuro"); Shot(w, "sesion-oscuro"); Shot(w.ActionsMenu(), "menu-acciones-oscuro"); Theme("claro");

                Files(w, host);

                w.Activate(); w.SetFullScreen(true); Pump(400);
                Check("pantalla completa, con la barra a la vista al empezar", w.WindowState == WindowState.Maximized && w.WindowStyle == WindowStyle.None && w.BarShown && !Get<FrameworkElement>(w, "BarPlace").IsVisible);
                Check("la barra se esconde sola", Wait(6000, () => !w.BarShown));
                Check("la imagen sigue", w.Surface.Player.Stats().Fps > 0);
                w.SetFullScreen(false); Pump(300);
                Check("y vuelve a la ventana", w.WindowState == WindowState.Normal && w.WindowStyle == WindowStyle.SingleBorderWindow && w.BarShown && Get<FrameworkElement>(w, "Bar").IsVisible);

                host.Settings.AllowControl = false; host.Session.SettingsChanged();
                Check("si el otro equipo quita el control, se avisa", Wait(3000, () => Get<FrameworkElement>(w, "Notice").IsVisible && Get<TextBlock>(w, "NoticeText").Text.StartsWith("Solo puedes mirar")));
                Shot(w, "sesion-solo-mirar");
                host.Settings.AllowControl = true; host.Session.SettingsChanged();
                Check("y al devolverlo desaparece el aviso", Wait(3000, () => !Get<FrameworkElement>(w, "Notice").IsVisible));

                link.Cortar();
                bool noticed = Wait(4000, () => Get<FrameworkElement>(w, "Notice").IsVisible && Get<TextBlock>(w, "NoticeText").Text.StartsWith("Volviendo"));
                Check("un corte se avisa sin quitar la imagen", noticed && w.Surface.Visibility == Visibility.Visible);
                Check("y se recupera solo", Wait(8000, () => w.Client.Phase == Phase.Active && !Get<FrameworkElement>(w, "Notice").IsVisible));

                host.Session.End(ByeReason.Closed);
                Check("si cierran desde allí, lo cuenta", Wait(4000, () => Get<TextBlock>(w, "PanelTitle").Text == "Sesión terminada" && Get<Button>(w, "Again").IsVisible));
                Shot(w, "sesion-terminada");
                Click(w, "Again");
                Check("volver a conectar no pide la contraseña otra vez", Wait(8000, () => w.Client != null && w.Client.Phase == Phase.Active));

                w.Close();
                Check("al desconectar se cierra la ventana", Wait(6000, () => shell.Sessions.Count == 0) && Wait(3000, () => host.Session == null));

                shell.Connect(saved);
                w = shell.Sessions[0];
                Check("desde la lista entra directamente", Wait(8000, () => w.Client != null && w.Client.Phase == Phase.Active && w.Surface.Visibility == Visibility.Visible));
                w.Close(); Wait(6000, () => shell.Sessions.Count == 0);
            }

            ByNumber(shell, s, book);

            var alive = new SavedHost(); alive.Address = "127.0.0.1:1"; alive.Name = "Sin Puente"; alive.Password = s.Protect("x"); alive.Macs.Add("00-11-22-33-44-55");
            shell.Connect(alive);
            SessionWindow on2 = shell.Sessions[0];
            Check("equipo encendido sin Puente: lo dice y no ofrece encenderlo", Wait(15000, () => Get<TextBlock>(on2, "PanelTitle").Text == "No se ha podido conectar") && Get<TextBlock>(on2, "PanelText").Text.StartsWith("El equipo responde") && !Get<Button>(on2, "WakeUp").IsVisible);
            on2.Close(); Wait(6000, () => shell.Sessions.Count == 0);

            var gone = new SavedHost(); gone.Address = "equipo-apagado.invalid"; gone.Name = "Equipo apagado"; gone.Password = s.Protect("x"); gone.Macs.Add("00-11-22-33-44-55");
            shell.Connect(gone);
            SessionWindow off = shell.Sessions[0];
            Shot(off, "sesion-conectando");
            Check("equipo apagado: lo explica y ofrece encenderlo", Wait(15000, () => Get<TextBlock>(off, "PanelTitle").Text == "No se ha podido conectar" && Get<Button>(off, "WakeUp").IsVisible));
            Console.WriteLine("  «" + Get<TextBlock>(off, "PanelText").Text + "»");
            Shot(off, "sesion-apagado");
            off.Close(); Wait(6000, () => shell.Sessions.Count == 0);

            Faulty(shell, book);
        }

        // Al otro equipo le falla el codificador, y al rato la tarjeta entera: la imagen sigue y la ventana dice que pasa.
        static void Faulty(Shell shell, AddressBook book)
        {
            Console.WriteLine("Sesión con un equipo al que le falla la tarjeta");
            MfEncoder.TestForget();
            MfEncoder.TestEncoders = delegate(bool hardware, List<IMFActivate> all) { return hardware ? new List<IMFActivate> { new ActivadorSimulado(all[0], "Intel® Quick Sync Video H.264 Encoder MFT", Manera.FallaAlRecoger) } : all; };
            using (HostServer host = PruebaSesion.NewHost("averiado", x => { x.AllowAudio = false; }))
            {
                string address = "127.0.0.1:" + host.Port;
                shell.Connect(address); SessionWindow w = shell.Sessions[0];
                Wait(5000, () => Get<FrameworkElement>(w, "Form").IsVisible && w.Surface.Player != null);
                Get<PasswordBox>(w, "Secret").Password = host.TemporaryPassword; Click(w, "Enter");
                Check("la imagen llega igual", Wait(10000, () => w.Client != null && w.Client.Phase == Phase.Active && w.Surface.Visibility == Visibility.Visible && w.Surface.Player.Stats().ExactShare > 0.6));
                Pump(1500); FrameworkElement card = w.InfoCard(); Shot(card, "sesion-detalles-fallo");
                string codec = Texts(card).Find(t => t.StartsWith("Codifica:")) ?? "";
                Console.WriteLine("  «" + codec.Replace("\r", "").Replace("\n", " / ") + "»");
                Check("los detalles dicen qué codificador usa y cuál ha fallado", codec.StartsWith("Codifica: H264 Encoder MFT") && codec.Contains("Intel® Quick Sync Video H.264 Encoder MFT"));

                PruebaSesion.CardFaults = 12; PruebaSesion.Pattern.Lose = true;
                Check("si no consigue enviar nada, se avisa", Wait(8000, () => Get<FrameworkElement>(w, "Notice").IsVisible && Get<TextBlock>(w, "NoticeText").Text.StartsWith("El otro equipo no consigue enviar su pantalla: ")));
                Console.WriteLine("  «" + Get<TextBlock>(w, "NoticeText").Text + "»"); Shot(w, "sesion-averiada");
                Check("y al recuperarse desaparece", Wait(15000, () => !Get<FrameworkElement>(w, "Notice").IsVisible) && w.Surface.Player.Stats().Fps > 0);

                // Como hacian las versiones anteriores: vuelve siempre al codificador que falla.
                MfEncoder.TestEncoders = delegate(bool hardware, List<IMFActivate> all) { MfEncoder.TestForget(); return new List<IMFActivate> { new ActivadorSimulado(all[0], "Averiado", Manera.FallaAlRecoger) }; };
                PruebaSesion.CardFaults = 1; PruebaSesion.Pattern.Lose = true;
                Check("si el otro equipo insiste sin conseguirlo, dice que hay que actualizarlo", Wait(9000, () => Get<FrameworkElement>(w, "Notice").IsVisible && Get<TextBlock>(w, "NoticeText").Text.Contains("Pon en él Puente 1.3")));
                Shot(w, "sesion-actualizar");
                MfEncoder.TestEncoders = null; MfEncoder.TestForget();
                Check("y si llega vídeo, el aviso se quita", Wait(9000, () => !Get<FrameworkElement>(w, "Notice").IsVisible && w.Surface.Player.Stats().Fps > 0));
                w.Close(); Wait(6000, () => shell.Sessions.Count == 0);
                SavedHost saved = book.Find(address); if (saved != null) book.Hosts.Remove(saved);
            }
            MfEncoder.TestEncoders = null; MfEncoder.TestForget();
        }

        // Escribir el numero del otro equipo, su contrasena y dentro.
        static void ByNumber(Shell shell, Settings s, AddressBook book)
        {
            Console.WriteLine("Sesión por número");
            s.AccessEnabled = false; shell.AccessSettingsChanged(true); // el puerto de busqueda es uno por proceso: se le deja al otro
            using (HostServer host = PruebaSesion.NewHost("otro", x => { x.AllowAudio = false; }))
            {
                MainWindow m = shell.Main; string id = host.Settings.DeviceId;
                Get<TextBox>(m, "To").Text = Target.FormatId(id); Click(m, "Go");
                SessionWindow w = shell.Sessions[0];
                Check("pide la contraseña de ese número", Wait(5000, () => Get<FrameworkElement>(w, "Form").IsVisible) && Get<TextBlock>(w, "PanelTitle").Text == Target.FormatId(id) && w.Title.StartsWith(Target.FormatId(id)));
                Check("y la barra no ofrece nada que necesite estar dentro", w.Client == null && !Get<Button>(w, "Screens").IsVisible && new[] { "View", "Actions", "Files", "Info" }.All(n => !Get<Button>(w, n).IsEnabled) && Get<Button>(w, "Close").IsEnabled);
                Shot(w, "sesion-numero");
                Get<PasswordBox>(w, "Secret").Password = host.TemporaryPassword; double t = Clock.Ms; Click(w, "Enter");
                Check("y entra", Wait(10000, () => w.Client != null && w.Client.Phase == Phase.Active && w.Surface.Visibility == Visibility.Visible));
                Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
                SavedHost saved = book.Find(id);
                Check("lo guarda por su número, y apunta la dirección", saved != null && saved.Address == id && saved.Others.Contains("127.0.0.1:" + host.Port) && saved.Name == Environment.MachineName && book.Hosts.FindAll(x => x.Number() == id).Count == 1);
                w.Close(); Wait(6000, () => shell.Sessions.Count == 0);

                shell.Connect("123-456-789"); w = shell.Sessions[0];
                Wait(5000, () => Get<FrameworkElement>(w, "Form").IsVisible && w.Surface.Player != null);
                Get<PasswordBox>(w, "Secret").Password = "x"; Click(w, "Enter");
                Check("si nadie tiene ese número, lo explica", Wait(8000, () => Get<TextBlock>(w, "PanelTitle").Text == "No se ha podido conectar") && Get<TextBlock>(w, "PanelText").Text.StartsWith("En esta red no hay ningún equipo con el número 123 456 789"));
                Shot(w, "sesion-numero-nadie");
                w.Close(); Wait(6000, () => shell.Sessions.Count == 0);
            }
            s.AccessEnabled = true; shell.AccessSettingsChanged(true);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        // Pulsa en la zona de video con mensajes de raton y mira donde caeria el clic en el otro equipo.
        static void Mouse(SessionWindow w)
        {
            IntPtr h = w.Surface.Handle; ViewRect v = w.Surface.Player.CurrentView();
            int vw = Win32.GetSystemMetrics(78), vh = Win32.GetSystemMetrics(79); bool good = true;
            foreach (double[] at in new[] { new[] { 0.0, 0 }, new[] { 0.5, 0.5 }, new[] { 0.25, 0.8 }, new[] { 1.0, 1 } })
            {
                int x = v.DstX + (int)Math.Round((v.DstWidth - 1) * at[0]), y = v.DstY + (int)Math.Round((v.DstHeight - 1) * at[1]);
                IntPtr pos = (IntPtr)(y << 16 | x);
                PruebaSesion.TakeInputs();
                SendMessage(h, 0x0200, IntPtr.Zero, pos); SendMessage(h, 0x0201, (IntPtr)1, pos); SendMessage(h, 0x0202, IntPtr.Zero, pos); SendMessage(h, 0x020A, (IntPtr)(120 << 16), pos);
                var got = new List<Win32.INPUT>();
                Wait(2000, () => { got.AddRange(PruebaSesion.TakeInputs()); return got.Any(i => (i.Mouse.Flags & Win32.MOUSE_WHEEL) != 0); });
                Win32.INPUT move = got.LastOrDefault(i => i.Type == 0 && (i.Mouse.Flags & Win32.MOUSE_ABSOLUTE) != 0);
                int px = (int)((long)move.Mouse.X * vw / 65536), py = (int)((long)move.Mouse.Y * vh / 65536);
                double ex = at[0] * 1919, ey = at[1] * 1079;
                bool ok = got.Any(i => (i.Mouse.Flags & 2) != 0) && got.Any(i => (i.Mouse.Flags & 4) != 0) && (at[0] == 0 || at[0] == 1 ? px == (int)ex && py == (int)ey : Math.Abs(px - ex) <= 2 && Math.Abs(py - ey) <= 2);
                if (!ok) Console.WriteLine("    en {0:0.00}, {1:0.00}: llega a {2}, {3}", at[0], at[1], px, py);
                good &= ok;
            }
            Check("los clics caen en el punto exacto, también en las esquinas", good);
            Check("al pulsar en la imagen, el teclado pasa al otro equipo", Wait(1500, () => w.Surface.HasKeyboard && KeyboardHook.Installed));
            Get<Button>(w, "Info").Focus();
            Check("y al salir de ella vuelve a este", Wait(1500, () => !w.Surface.HasKeyboard && !KeyboardHook.Installed));
        }

        static void Files(SessionWindow w, HostServer host)
        {
            Console.WriteLine("Archivos");
            string here = Path.Combine(PruebaSesion.Folder, "aqui"), there = Path.Combine(PruebaSesion.Folder, "alli");
            Directory.CreateDirectory(Path.Combine(here, "Facturas 2026")); Directory.CreateDirectory(there);
            var rnd = new Random(3); var data = new byte[3000000]; rnd.NextBytes(data);
            File.WriteAllBytes(Path.Combine(here, "Presupuesto cocina.pdf"), data); File.WriteAllBytes(Path.Combine(here, "foto (10).jpg"), new byte[812345]); File.WriteAllBytes(Path.Combine(here, "foto (2).jpg"), new byte[612345]);
            File.WriteAllText(Path.Combine(here, "notas.txt"), "hola"); File.WriteAllBytes(Path.Combine(there, "copia.zip"), new byte[50000]);

            FilesWindow f = w.OpenFiles();
            var left = (FrameworkElement)Get<ContentControl>(f, "Left").Content; var right = (FrameworkElement)Get<ContentControl>(f, "Right").Content;
            ListBox ll = left.Get<ListBox>("List"), rl = right.Get<ListBox>("List");
            Check("enseña las unidades y carpetas de los dos equipos", Wait(8000, () => ll.Items.Count > 1 && rl.Items.Count > 1));
            f.View.ShowRemote(there); Enter(left, here);
            Check("abre una carpeta en cada lado", Wait(5000, () => ll.Items.Count == 5 && rl.Items.Count == 1));
            Check("orden natural y carpetas delante", string.Join("|", ll.Items.Cast<FileRow>().Select(r => r.Name)) == "Facturas 2026|foto (2).jpg|foto (10).jpg|notas.txt|Presupuesto cocina.pdf");
            foreach (FileRow r in ll.Items) if (r.Name.StartsWith("Pre") || r.Name.StartsWith("Fac")) ll.SelectedItems.Add(r);
            Click(f, "Send");
            Check("copia lo marcado y refresca el destino", Wait(8000, () => rl.Items.Count == 3) && File.Exists(Path.Combine(there, "Presupuesto cocina.pdf")) && Directory.Exists(Path.Combine(there, "Facturas 2026")));
            Check("el archivo llega idéntico", File.ReadAllBytes(Path.Combine(there, "Presupuesto cocina.pdf")).SequenceEqual(data));

            // Otra vez el mismo: pregunta que hacer.
            OnDialog(delegate(Window d) { Shot(d, "dialogo-ya-existe"); Click(ButtonWith(d, "Guardar los dos")); });
            ll.SelectedItems.Clear(); foreach (FileRow r in ll.Items) if (r.Name.StartsWith("Pre")) ll.SelectedItem = r;
            Click(f, "Send");
            Check("si ya existe pregunta, y guarda los dos", Wait(8000, () => rl.Items.Count == 4) && File.Exists(Path.Combine(there, "Presupuesto cocina (2).pdf")));
            Shot(f, "archivos-claro");
            Theme("oscuro"); Shot(f, "archivos-oscuro"); Theme("claro");

            OnDialog(delegate(Window d) { TextBox t = Tree(d).OfType<TextBox>().First(); t.Text = "ma?la"; Click(ButtonWith(d, "Crear")); Check("nombre no válido: no lo acepta", d.IsVisible); Shot(d, "dialogo-carpeta"); t.Text = "Nueva"; Click(ButtonWith(d, "Crear")); });
            Click(right.Get<Button>("New"));
            Check("crea una carpeta en el otro equipo", Wait(4000, () => Directory.Exists(Path.Combine(there, "Nueva")) && rl.Items.Count == 5));
            Enter(right, Path.Combine(there, "no existe"));
            Check("carpeta que no existe: lo dice", Wait(4000, () => right.Get<TextBlock>("Empty").Text == "La carpeta no existe."));
            f.Close();
            Check("al cerrarla solo se esconde", !f.IsVisible && w.OpenFiles() == f && f.IsVisible);
            f.Close();
        }

        // ------------------------------------------------------------ solo archivos

        static FrameworkElement FilesOf(SessionWindow w) { return (FrameworkElement)Get<Border>(w, "VideoPlace").Child; }
        static FrameworkElement Side(SessionWindow w, string side) { return (FrameworkElement)FilesOf(w).Get<ContentControl>(side).Content; }
        static bool InFiles(SessionWindow w) { return w.Client != null && w.Client.Phase == Phase.Active && FilesOf(w) != null && FilesOf(w).IsVisible; }
        static void Pick(ListBox l, string name) { l.SelectedItems.Clear(); l.SelectedItem = l.Items.Cast<FileRow>().First(r => r.Name == name); }

        // Suelta archivos sobre algo, como si vinieran del Explorador.
        static bool Drop(UIElement on, params string[] paths)
        {
            var data = new DataObject(DataFormats.FileDrop, paths); bool ok = false;
            foreach (RoutedEvent what in new[] { DragDrop.DragOverEvent, DragDrop.DropEvent })
            {
                var e = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, new object[] { data, DragDropKeyStates.None, DragDropEffects.Copy, on, new Point() }, null);
                e.RoutedEvent = what; on.RaiseEvent(e);
                if (what == DragDrop.DragOverEvent) ok = e.Handled && e.Effects == DragDropEffects.Copy;
            }
            return ok;
        }

        static void OnlyFiles(Shell shell, Settings s, AddressBook book)
        {
            Console.WriteLine("Solo archivos, desde la ventana principal");
            string here = Path.Combine(PruebaSesion.Folder, "mio"), there = Path.Combine(PruebaSesion.Folder, "suyo"), desk = Folders.TestDesktop;
            Directory.CreateDirectory(here); Directory.CreateDirectory(there);
            var data = new byte[5000000]; new Random(5).NextBytes(data);
            File.WriteAllBytes(Path.Combine(here, "Vacaciones.mp4"), data); File.WriteAllText(Path.Combine(there, "informe.docx"), "informe");
            MainWindow m = shell.Main; TextBox to = Get<TextBox>(m, "To");
            using (HostServer host = PruebaSesion.NewHost("copias", x => { x.AllowAudio = false; }))
            using (var link = new EnlaceLento(host.Port, 0, 0))
            {
                string at = "127.0.0.1:" + link.Port;
                to.Text = "1234 5678"; Click(m, "GoFiles");
                Check("número mal escrito: lo explica igual que al conectar", Get<TextBlock>(m, "ToError").IsVisible && shell.Sessions.Count == 0);
                to.Text = at; Click(m, "GoFiles");
                SessionWindow w = shell.Sessions[0];
                Check("pide la contraseña, y la barra no ofrece nada de la pantalla", Wait(5000, () => Get<FrameworkElement>(w, "Form").IsVisible) && w.OnlyFiles && w.Title == "Archivos: " + at + " — Puente" && new[] { "BarLine", "Screens", "View", "Actions", "Files", "Full", "Sound" }.All(n => !Get<FrameworkElement>(w, n).IsVisible) && Get<Button>(w, "Close").IsVisible);
                Shot(w, "copias-contrasena");
                Get<PasswordBox>(w, "Secret").Password = "no es esta"; Click(w, "Enter");
                Check("contraseña mala: la vuelve a pedir", Wait(8000, () => Get<TextBlock>(w, "FormError").IsVisible && Get<TextBlock>(w, "FormError").Text != ""));
                Get<CheckBox>(w, "Remember").IsChecked = true; Get<PasswordBox>(w, "Secret").Password = host.TemporaryPassword; Click(w, "Enter");
                bool on = Wait(8000, () => InFiles(w));
                Check("entra directamente en las carpetas de los dos equipos", on);
                if (!on) { Console.WriteLine("  " + w.Client.Phase + ": " + w.Client.Detail); return; }
                FrameworkElement view = FilesOf(w), left = Side(w, "Left"), right = Side(w, "Right"); ListBox ll = left.Get<ListBox>("List"), rl = right.Get<ListBox>("List");
                Check("sin ver la pantalla", Wait(5000, () => ll.Items.Count > 1 && rl.Items.Count > 1) && host.Session == null && host.Sessions.Count == 1 && w.Surface.Player == null && !Get<FrameworkElement>(w, "Notice").IsVisible);
                Check("el teclado queda en la lista", ll.IsKeyboardFocusWithin || !w.IsActive);
                SavedHost saved = book.Find(at);
                Check("queda guardado con su nombre", saved != null && saved.Name == Environment.MachineName && saved.Password != "" && w.Title == "Archivos: " + Environment.MachineName + " — Puente" && right.Get<TextBlock>("Title").Text == Environment.MachineName);
                Enter(left, here); Enter(right, there);
                Wait(5000, () => ll.Items.Count == 1 && rl.Items.Count == 1);
                ll.SelectedIndex = 0; Click(view.Get<Button>("Send"));
                Check("envía un archivo", Wait(8000, () => rl.Items.Count == 2) && File.ReadAllBytes(Path.Combine(there, "Vacaciones.mp4")).SequenceEqual(data));
                Pick(rl, "informe.docx"); Click(view.Get<Button>("Bring"));
                Check("y trae otro", Wait(8000, () => ll.Items.Count == 2) && File.ReadAllText(Path.Combine(here, "informe.docx")) == "informe");
                Shot(w, "copias-claro"); Shot(w.InfoCard(), "copias-detalles"); Theme("oscuro"); Shot(w, "copias-oscuro"); Theme("claro");
                double wide = w.Width, high = w.Height; w.Width = w.MinWidth; w.Height = w.MinHeight; Shot(w, "copias-pequena"); w.Width = wide; w.Height = high;
                string trip = Path.Combine(here, "Viaje"), arrived = Path.Combine(there, "Viaje"); Directory.CreateDirectory(trip);
                foreach (string n in new[] { "1.jpg", "2.jpg", "Presupuesto.xlsx" }) File.WriteAllText(Path.Combine(trip, n), n);
                Click(left.Get<Button>("Reload")); Wait(4000, () => ll.Items.Count == 3); Pick(ll, "Viaje");
                using (new FileStream(Path.Combine(trip, "Presupuesto.xlsx"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Click(view.Get<Button>("Send"));
                    Check("una carpeta con un archivo abierto en otro programa: copia lo demás y dice cuál falta", Wait(8000, () => Texts(w).Contains("Todo copiado menos «Presupuesto.xlsx»: Otro programa está usando el archivo.")) && File.Exists(Path.Combine(arrived, "2.jpg")) && !File.Exists(Path.Combine(arrived, "Presupuesto.xlsx")));
                    Shot(w, "copias-incompleta"); w.Width = w.MinWidth; w.Height = w.MinHeight; Shot(w, "copias-incompleta-pequena"); w.Width = wide; w.Height = high;
                }
                Click(Tree(view).OfType<Button>().First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Volver a intentarlo: Viaje"));
                Check("y al reintentar llega ese", Wait(8000, () => File.Exists(Path.Combine(arrived, "Presupuesto.xlsx"))) && Wait(3000, () => !Texts(w).Any(t => t.StartsWith("Todo copiado"))));
                Wait(500, () => false); Directory.Delete(trip, true); Directory.Delete(arrived, true);

                shell.Connect(saved, true); shell.Told(Shell.FilesWord + at);
                Check("si se vuelven a pedir, sale la misma ventana", shell.Sessions.Count == 1);
                shell.Connect(saved);
                SessionWindow v = shell.Sessions[1];
                Check("la pantalla se abre aparte, sin cerrar los archivos", Wait(8000, () => v.Client != null && v.Client.Phase == Phase.Active && v.Surface.Visibility == Visibility.Visible) && InFiles(w) && host.Sessions.Count == 2 && host.Session != null);
                w.Close(); Wait(6000, () => shell.Sessions.Count == 1);
                shell.Connect(saved, true);
                Check("con la pantalla ya abierta, van por esa misma conexión", shell.Sessions.Count == 1 && app.Windows.OfType<FilesWindow>().Any(x => x.IsVisible) && host.Sessions.Count == 1);
                v.Close(); Wait(6000, () => shell.Sessions.Count == 0);

                Console.WriteLine("Cortes y permisos");
                shell.Told(Shell.FilesWord + at); w = shell.Sessions[0];
                Check("desde la lista entra sin preguntar nada", w.OnlyFiles && Wait(8000, () => InFiles(w)));
                right = Side(w, "Right"); rl = right.Get<ListBox>("List"); Enter(right, there); Wait(4000, () => rl.Items.Count == 2);
                link.Bloqueado = true; link.Cortar();
                Check("un corte se avisa, con las carpetas a la vista", Wait(4000, () => Get<FrameworkElement>(w, "Notice").IsVisible && Get<TextBlock>(w, "NoticeText").Text.StartsWith("Volviendo")) && FilesOf(w).IsVisible);
                Click(right.Get<Button>("Reload"));
                Check("mientras tanto, lo que se pida dice que no hay conexión", Wait(3000, () => right.Get<TextBlock>("Empty").Text == "No hay conexión.") && rl.Items.Count == 0);
                Shot(w, "copias-corte");
                link.Bloqueado = false;
                Check("y al volver se leen de nuevo", Wait(10000, () => InFiles(w) && !Get<FrameworkElement>(w, "Notice").IsVisible && rl.Items.Count == 2));
                host.Settings.AllowFiles = false; host.SettingsChanged();
                bool told = Wait(4000, () => Get<TextBlock>(w, "PanelTitle").Text == "Sesión terminada" && Get<TextBlock>(w, "PanelText").Text.Contains("desactivados los archivos"));
                Check("si el otro equipo quita el permiso, lo explica: " + Get<TextBlock>(w, "PanelText").Text, told && !FilesOf(w).IsVisible);
                Shot(w, "copias-terminada");
                host.Settings.AllowFiles = true; Click(w, "Again");
                Check("al devolverlo se puede volver", Wait(8000, () => InFiles(w) && rl.Items.Count == 2));
                w.Close(); Wait(6000, () => shell.Sessions.Count == 0);

                Console.WriteLine("Desde la tarjeta del equipo");
                Func<string, Button> named = n => Tree(Get<WrapPanel>(m, "Saved")).OfType<Button>().First(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith(n + Environment.MachineName));
                m.RefreshHosts(); m.UpdateLayout();
                Click(named("Copiar archivos con "));
                Check("su botón de archivos no abre también la pantalla", shell.Sessions.Count == 1 && shell.Sessions[0].OnlyFiles && Wait(8000, () => InFiles(shell.Sessions[0])));
                shell.Sessions[0].Close(); Wait(6000, () => shell.Sessions.Count == 0); m.UpdateLayout();
                bool takes = Drop(named("Conectar con "), Path.Combine(here, "Vacaciones.mp4"), Path.Combine(here, "informe.docx"));
                Check("lo que se suelta encima llega al escritorio del otro", takes && Wait(10000, () => File.Exists(Path.Combine(desk, "Vacaciones.mp4")) && File.Exists(Path.Combine(desk, "informe.docx"))) && shell.Sessions.Count == 1 && File.ReadAllBytes(Path.Combine(desk, "Vacaciones.mp4")).SequenceEqual(data));
                w = shell.Sessions[0]; rl = Side(w, "Right").Get<ListBox>("List");
                Check("y se enseña dónde ha quedado", Wait(4000, () => Side(w, "Right").Get<TextBox>("Path").Text == desk && rl.Items.Count == 2));
                Shot(w, "copias-soltado");
                File.WriteAllText(Path.Combine(here, "otro.txt"), "otro"); Drop(named("Conectar con "), Path.Combine(here, "otro.txt"));
                Check("con la ventana ya abierta, por la misma", Wait(8000, () => File.Exists(Path.Combine(desk, "otro.txt"))) && shell.Sessions.Count == 1);
                w.Close(); Wait(6000, () => shell.Sessions.Count == 0);
            }

            var a = new RemoteClient.Access(); a.Address = "127.0.0.1:" + shell.Access.State.Port; a.Password = shell.Access.State.Password;
            using (var c = new RemoteClient(a, new ViewOptions(), null))
            {
                Check("cuando alguien entra aquí, la ventana dice quién y a qué", Wait(6000, () => Get<TextBlock>(m, "StateText").Text == Environment.MachineName + " está conectado ahora, solo para copiar archivos"));
                Shot(m, "principal-copiando");
            }
            Check("y cuando se va, deja de decirlo", Wait(4000, () => Get<TextBlock>(m, "StateText").Text.StartsWith("Listo")));
        }

        static void FilesNotices()
        {
            Console.WriteLine("Avisos en el equipo al que entran por archivos");
            using (HostServer host = PruebaSesion.NewHost("avisos", x => { x.AskFirst = true; x.AllowAudio = false; }))
            using (new HostNotices(host))
            {
                var before = new HashSet<Window>(app.Windows.Cast<Window>());
                Func<Window, Window> other = not => app.Windows.Cast<Window>().FirstOrDefault(x => !before.Contains(x) && x != not && x.IsVisible);
                var a = new RemoteClient.Access(); a.Address = "127.0.0.1:" + host.Port; a.Password = host.TemporaryPassword;
                using (var c = new RemoteClient(a, new ViewOptions(), null))
                {
                    Window ask = null, banner = null;
                    Check("pregunta, y dice que es para copiar archivos", Wait(6000, () => (ask = other(null)) != null) && Texts(ask).Any(t => t.EndsWith("quiere copiar archivos con este equipo")) && Texts(ask).Any(t => t.Contains("ver, copiar y borrar archivos, pero no ver la pantalla")));
                    if (ask == null) return;
                    Shot(ask, "permiso-archivos");
                    Click(ButtonWith(ask, "Permitir"));
                    Check("al permitirlo entra y se avisa", Wait(5000, () => c.Phase == Phase.Active && (banner = other(ask)) != null) && Texts(banner).Any(t => t.Contains("tiene acceso a los archivos de este equipo")));
                    if (banner == null) return;
                    Shot(banner, "aviso-archivos");
                    host.Settings.AskFirst = false;
                    using (var v = new PruebaSesion.View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
                    {
                        Func<List<Button>> ends = () => Tree(banner).OfType<Button>().ToList();
                        Check("con otro viendo la pantalla, una línea para cada uno", Wait(6000, () => v.Active && ends().Count == 2) && banner.IsVisible && other(ask) == banner);
                        Shot(banner, "aviso-dos"); Theme("oscuro"); Shot(banner, "aviso-dos-oscuro"); Theme("claro");
                        Click(ends()[0]);
                        Check("cada uno se corta por separado", Wait(4000, () => v.Client.Phase == Phase.Ended && ends().Count == 1) && c.Phase == Phase.Active && banner.IsVisible);
                        Click(ends()[0]);
                        Check("y sin nadie, el aviso se quita", Wait(4000, () => c.Phase == Phase.Ended && !banner.IsVisible));
                    }
                }
            }
        }

        // Escribe una ruta en la casilla de la carpeta y pulsa Intro.
        static void Enter(FrameworkElement pane, string path)
        {
            TextBox t = pane.Get<TextBox>("Path"); t.Text = path; PressEnter(t);
        }

        static void DialogsAndNotices()
        {
            Console.WriteLine("Avisos en el equipo controlado");
            using (HostServer host = PruebaSesion.NewHost("avisos", x => { x.AskFirst = true; x.AllowAudio = false; }))
            using (new HostNotices(host))
            {
                var before = new HashSet<Window>(app.Windows.Cast<Window>());
                using (var v = new PruebaSesion.View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
                {
                    Window ask = null;
                    Check("pregunta antes de dejar entrar", Wait(6000, () => (ask = app.Windows.Cast<Window>().FirstOrDefault(x => !before.Contains(x) && x.IsVisible)) != null && v.Client.Phase == Phase.Waiting));
                    if (ask == null) return;
                    Shot(ask, "permiso");
                    Click(ButtonWith(ask, "Permitir"));
                    Window banner = null;
                    Check("al permitirlo entra, y se avisa de quién está conectado", Wait(5000, () => v.Active && (banner = app.Windows.Cast<Window>().FirstOrDefault(x => !before.Contains(x) && x != ask && x.IsVisible)) != null));
                    if (banner == null) return;
                    Shot(banner, "aviso-conectado"); Theme("oscuro"); Shot(banner, "aviso-conectado-oscuro"); Theme("claro");
                    Click(ButtonWith(banner, "Desconectar"));
                    Check("el botón Desconectar echa al visor", Wait(4000, () => v.Client.Phase == Phase.Ended) && Wait(2000, () => !banner.IsVisible));
                }
                using (var v = new PruebaSesion.View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
                {
                    Window ask = null;
                    Wait(6000, () => (ask = app.Windows.Cast<Window>().FirstOrDefault(x => !before.Contains(x) && x.IsVisible)) != null);
                    if (ask != null) Click(ButtonWith(ask, "Rechazar"));
                    Check("al rechazarlo no entra", Wait(4000, () => v.Client.Phase == Phase.Ended) && v.Client.Detail.Contains("no han aceptado"));
                }
                using (var v = new PruebaSesion.View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
                {
                    Window ask = null;
                    Wait(6000, () => (ask = app.Windows.Cast<Window>().FirstOrDefault(x => !before.Contains(x) && x.IsVisible)) != null);
                    v.Client.Dispose();
                    Check("si el visor se cansa de esperar, la pregunta se quita", ask != null && Wait(4000, () => !ask.IsVisible));
                }
            }
        }
    }
}
