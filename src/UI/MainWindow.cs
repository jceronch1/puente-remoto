// Ventana principal: datos para entrar en este equipo y lista de equipos a los que conectar.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using Puente.App;
using Puente.Host;
using Puente.Net;
using Puente.Service;

namespace Puente.UI
{
    public sealed class MainWindow : Window
    {
        readonly Shell shell;
        readonly FrameworkElement root;
        readonly DispatcherTimer timer;
        List<FoundHost> found = new List<FoundHost>();
        bool searching, searched;
        string shown;
        double nextSearch, nextFirewall;
        FirewallState firewall = FirewallState.Unknown;
        readonly SignIn signIn = new SignIn(); Action idAction = delegate { };
        /// <summary>Solo para pruebas: equipos de ejemplo en lugar de buscar en la red.</summary>
        public static List<FoundHost> TestFound;

        public MainWindow(Shell shell)
        {
            this.shell = shell;
            Title = "Puente"; Width = 1000; Height = 660; MinWidth = 800; MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            root = Ui.Fill(this, "Principal.xaml");

            Text("Computer").Text = Environment.MachineName;
            root.Get<Button>("Settings").Content = Ui.Labeled("\uE713", "Ajustes");
            Click("Settings", delegate { shell.ShowSettings(0); });
            Copy("CopyAddress", () => Text("Address").Text);
            Copy("CopyPublic", () => shell.Access.State.PublicAddress);
            Copy("CopyId", () => Target.FormatId(shell.Access.State.Id));
            Click("IdLink", delegate { idAction(); });
            Copy("CopyPassword", () => shell.Access.State.Password);
            Click("NewPassword", delegate { shell.Access.Renew(); });
            CheckBox on = root.Get<CheckBox>("Enabled");
            on.Click += delegate { shell.Settings.AccessEnabled = on.IsChecked == true; shell.AccessSettingsChanged(true); };
            Click("WarningButton", FixWarning);

            TextBox to = root.Get<TextBox>("To");
            to.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) Connect(false); };
            to.TextChanged += delegate { Text("ToError").Show(false); };
            Click("Go", delegate { Connect(false); });
            root.Get<Button>("GoFiles").Content = Ui.Labeled("\uE8B7", "Archivos");
            Click("GoFiles", delegate { Connect(true); });
            Click("Search", Search);
            root.Get<ContentControl>("Searching").Content = Ui.Spinner(16);

            timer = new DispatcherTimer(); timer.Interval = TimeSpan.FromSeconds(1); timer.Tick += delegate { Tick(); };
            IsVisibleChanged += delegate { if (IsVisible) { timer.Start(); nextSearch = nextFirewall = 0; Refresh(); RefreshHosts(); Tick(); } else timer.Stop(); };
            Loaded += delegate { to.Focus(); };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e) { if (!shell.Exiting) { e.Cancel = true; Hide(); shell.MainHidden(); } };
        }

        TextBlock Text(string name) { return root.Get<TextBlock>(name); }
        void Click(string name, Action a) { root.Get<Button>(name).Click += delegate { a(); }; }

        void Copy(string name, Func<string> text)
        {
            Button b = root.Get<Button>(name);
            b.Click += delegate
            {
                Ui.Copy(text());
                b.Content = "\uE73E"; // visto bueno durante un momento
                var t = new DispatcherTimer(); t.Interval = TimeSpan.FromSeconds(1.2);
                t.Tick += delegate { t.Stop(); b.Content = "\uE8C8"; };
                t.Start();
            };
        }

        void Tick()
        {
            double now = Clock.Ms;
            if (now >= nextSearch && WindowState != WindowState.Minimized) Search();
            if (now >= nextFirewall && !shell.Access.Service && shell.Settings.AccessEnabled && TestFound == null)
            {
                nextFirewall = double.MaxValue;
                Util.Start("Cortafuegos", ThreadPriority.BelowNormal, delegate
                {
                    FirewallState f = Firewall.Check(System.Reflection.Assembly.GetExecutingAssembly().Location);
                    this.Post(delegate { firewall = f; nextFirewall = Clock.Ms + (f == FirewallState.Allowed || f == FirewallState.Unknown ? 120000 : 5000); Refresh(); });
                });
            }
        }

        // ------------------------------------------------------------ este equipo

        /// <summary>Muestra el estado actual del acceso a este equipo.</summary>
        public void Refresh()
        {
            AccessState a = shell.Access.State;
            string color, text;
            if (!a.Enabled) { color = "Dim"; text = "No admite conexiones"; }
            else if (a.Error != "") { color = "Bad"; text = "No puede recibir conexiones. " + a.Error; }
            else if (a.InSession) { color = "Accent"; text = a.Who("está conectado ahora", "están conectados ahora") + (a.FilesOnly ? ", solo para copiar archivos" : ""); }
            else { color = "Good"; text = shell.Access.Service ? "Listo para recibir conexiones, también sin iniciar sesión" : "Listo para recibir conexiones"; }
            root.Get<Ellipse>("StateDot").SetResourceReference(Shape.FillProperty, color);
            Text("StateText").Text = text;

            root.Get<FrameworkElement>("Data").Show(a.Enabled);
            List<IPAddress> ips = TestFound != null ? new List<IPAddress> { IPAddress.Parse("192.168.1.34") } : HostServer.LocalAddresses();
            string port = a.Port == 21900 || a.Port == 0 ? "" : ":" + a.Port;
            TextBlock address = Text("Address");
            address.Text = ips.Count == 0 ? "Sin red" : ips[0] + port;
            address.ToolTip = ips.Count > 1 ? "También: " + string.Join(", ", ips.Skip(1).Select(x => x + port)) : null;
            root.Get<Button>("CopyAddress").Show(ips.Count > 0);

            root.Get<FrameworkElement>("PublicBlock").Show(a.RouterEnabled);
            bool open = a.PublicAddress != "";
            Text("Public").Text = open ? a.PublicAddress : "…";
            root.Get<Button>("CopyPublic").Show(open);
            Text("PublicNote").Text = a.RouterError == "" ? "Preguntando al router…" : a.RouterError;
            Text("PublicNote").Show(!open);

            Text("Id").Text = a.Id == "" ? "…" : Target.FormatId(a.Id);
            root.Get<Button>("CopyId").Show(a.Id != "");
            signIn.Check(this, shell.Access);
            string link; Text("IdNote").Text = Reach(a, out link);
            Text("IdNote").ToolTip = a.InternetEnabled ? "Los demás lo encuentran en la red pública de BitTorrent. En ella se ve la dirección de Internet\nde este equipo, pero no su número ni su nombre. Se apaga en Ajustes, en «Por Internet»." : null;
            root.Get<Button>("IdLink").Show(link != null); root.Get<Button>("IdLink").Content = link;

            string p = a.Password;
            Text("Password").Text = p.Length == 8 ? p.Substring(0, 4) + " " + p.Substring(4) : p;
            Text("PasswordNote").Text = (shell.Access.Service ? "Cambia al reiniciar el equipo." : "Cambia cada vez que abres Puente.") + (a.HasPermanent ? " También vale la permanente." : "");

            bool blocked = a.Enabled && !shell.Access.Service && (firewall == FirewallState.Missing || firewall == FirewallState.Blocked);
            root.Get<FrameworkElement>("Warning").Show(blocked);
            Text("WarningText").Text = "El cortafuegos de Windows no deja que otros equipos lleguen a Puente.";
            root.Get<Button>("WarningButton").Content = Ui.Labeled("\uEA18", "Permitir");

            CheckBox on = root.Get<CheckBox>("Enabled");
            on.Show(!shell.Access.Service);
            on.IsChecked = shell.Settings.AccessEnabled;
        }

        // Desde donde se llega a este equipo con su numero, y que se puede hacer para que sea desde mas sitios (null si nada).
        string Reach(AccessState a, out string link)
        {
            const string Here = "Funciona en esta red";
            idAction = delegate { shell.ShowSettings(1); }; link = null;
            // Si el servidor es este mismo equipo, estar conectado a el no quiere decir que se llegue desde fuera.
            if ((a.RelayOnline && (!a.ServerEnabled || a.Invitation != "")) || (a.InternetReady && !a.InternetHard)) return Here + " y desde Internet.";
            bool tail = Tailscale.Last.State == TailscaleState.Running;
            if (a.RelayEnabled || a.ServerEnabled)
            {
                link = "Revisar el servidor";
                return Here + (tail ? " y con Tailscale. " : ". ") + (a.RelayOnline ? "Desde Internet aún no se llega a tu servidor." : a.RelayError != "" ? a.RelayError : "Conectando con tu servidor…");
            }
            if (tail) return Here + " y en tus equipos con Tailscale, estén donde estén.";
            if (a.TailEnabled && a.TailState == TailscaleState.NeedsLogin && !a.TailApproval)
            {
                link = "Iniciar sesión en Tailscale"; idAction = delegate { signIn.Press(this, shell.Access); };
                return Here + ". Para usarlo con Tailscale falta iniciar sesión.";
            }
            if (a.TailEnabled && a.TailState == TailscaleState.Starting) return Here + ". Poniendo Tailscale en marcha…";
            if (!a.InternetEnabled)
            {
                link = "Usarlo también desde Internet";
                if (!shell.Access.Service) idAction = delegate { if (shell.AskInternet(this)) Refresh(); };
                return Here + ", sin configurar nada.";
            }
            if (!a.InternetReady && !a.InternetFailed) return Here + ". Preparándolo para Internet…";
            link = "Usar también Tailscale";
            return Here + (a.InternetFailed ? ". Desde Internet ahora no: o no hay conexión, o esta red no lo permite." : " y por Internet, aunque no desde todas las redes: el router de aquí lo pone difícil.");
        }

        void FixWarning()
        {
            // Windows pide confirmacion de administrador antes de cambiar el cortafuegos.
            Util.Start("Cortafuegos", ThreadPriority.Normal, delegate { Installer.RunElevated("--cortafuegos"); this.Post(delegate { nextFirewall = 0; Tick(); }); });
        }

        // ------------------------------------------------------------ otros equipos

        void Connect(bool files)
        {
            TextBox to = root.Get<TextBox>("To");
            string text = to.Text.Trim(), problem = shell.Check(ref text);
            if (problem != null) { Text("ToError").Text = problem; Text("ToError").Show(true); to.Focus(); return; }
            to.Text = "";
            shell.Connect(text, files);
        }

        void Search()
        {
            nextSearch = Clock.Ms + 20000;
            if (TestFound != null) { found = TestFound; searched = true; RefreshHosts(); return; }
            if (searching) return;
            searching = true; RefreshHosts();
            string own = shell.Settings.DeviceTag;
            Util.Start("Búsqueda", ThreadPriority.BelowNormal, delegate
            {
                List<FoundHost> list = null;
                // Con Tailscale dura varios segundos: los que contestan se van viendo, sin quitar aun a los de la vez anterior.
                try { list = Discovery.Search(1500, own, delegate(List<FoundHost> some) { this.Post(delegate { found = some.Concat(found.Where(x => !some.Exists(y => y.Tag == x.Tag))).ToList(); RefreshHosts(); }); }); }
                catch (System.Net.Sockets.SocketException e) { Log.Warn("Búsqueda en la red: " + e.Message); }
                this.Post(delegate { searching = false; searched = true; if (list != null) found = list; Refresh(); RefreshHosts(); });
            });
        }

        public void RefreshHosts()
        {
            var saved = root.Get<WrapPanel>("Saved"); var near = root.Get<WrapPanel>("Found");
            List<SavedHost> mine = shell.Book.Hosts.OrderByDescending(x => x.LastUsed, StringComparer.Ordinal).ToList();
            List<FoundHost> others = found.Where(f => !mine.Exists(h => Same(h, f))).ToList();
            bool changed = false, tail = Tailscale.Last.State == TailscaleState.Running;
            foreach (SavedHost h in mine)
            {
                // El router puede haberle dado otra direccion.
                FoundHost f = found.Find(x => Same(h, x));
                if (f != null && h.Tag == f.Tag && f.Where != h.Address && Discovery.IsLan(h.Address) && Discovery.IsLan(f.Address)) { h.Address = f.Where; changed = true; }
            }
            if (changed) shell.Book.Save();

            root.Get<FrameworkElement>("SavedBlock").Show(mine.Count > 0);
            root.Get<FrameworkElement>("Searching").Show(searching);
            Text("NearTitle").Text = tail ? "En esta red y en Tailscale" : "En esta red";
            TextBlock none = Text("NoneFound");
            none.Show(others.Count == 0 && searched);
            none.Text = found.Count > 0 ? "No hay más equipos con Puente abierto."
                : (tail ? "Ningún otro equipo de esta red ni de tu Tailscale tiene Puente abierto." : "Ningún otro equipo de esta red tiene Puente abierto.") + " Copia Puente.exe al otro equipo y ábrelo: aparecerá aquí. Si está en otra red, escribe arriba su número.";

            // Las tarjetas solo se rehacen si cambia algo: hacerlo en cada busqueda quitaria el foco, y a veces un clic a medias.
            string now = string.Join("\n", mine.Select(h => string.Join("|", System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(h), h.Name, h.Address, string.Join(",", h.Others), found.Exists(x => Same(h, x))))) + "\n\n" + string.Join("\n", others.Select(x => string.Join("|", x.Name, x.Id, x.Where, x.Tag)));
            if (now == shown) return;
            shown = now;
            saved.Children.Clear(); near.Children.Clear();
            foreach (SavedHost h in mine) saved.Children.Add(Card(h, found.Find(x => Same(h, x))));
            foreach (FoundHost f in others)
            {
                FoundHost x = f;
                // Mejor su numero que su direccion: vale tambien desde otra red. Las versiones anteriores no lo dicen.
                near.Children.Add(Card(x.Name, x.Id != "" ? Target.FormatId(x.Id) : x.Where, x.Where, true, null, delegate { var h = new SavedHost(); h.Name = x.Name; h.Address = x.Id != "" ? x.Id : x.Where; h.Others.Add(x.Where); h.Tag = x.Tag; return h; }));
            }
        }

        static bool Same(SavedHost h, FoundHost f) { return h.Tag != "" ? h.Tag == f.Tag : h.Address == f.Where || (f.Id != "" && f.Id == h.Number()); }

        UIElement Card(SavedHost h, FoundHost near)
        {
            string id = h.Number(), line = id != "" ? Target.FormatId(id) : h.Address;
            string known = string.Join(", ", new[] { h.Address }.Concat(h.Others).Where(x => !Target.IsId(x)).Distinct());
            return Card(h.Name == "" ? line : h.Name, line, known, near != null, () => Menu(h), () => h);
        }

        internal ContextMenu Menu(SavedHost h)
        {
            var m = new ContextMenu();
            m.Items.Add(Ui.Item("Conectar", "\uE8AF", delegate { shell.Connect(h); }));
            m.Items.Add(Ui.Item("Copiar archivos", "\uE8B7", delegate { shell.Connect(h, true); }));
            if (h.Macs.Count > 0) m.Items.Add(Ui.Item("Encender", "\uE7E8", delegate { shell.Wake(h); Dialogs.Tell(this, "Señal de encendido enviada", "Si ese equipo admite el encendido por red (Wake-on-LAN) y está en esta red, tardará un momento en aparecer."); }));
            m.Items.Add(new Separator());
            m.Items.Add(Ui.Item("Cambiar nombre…", "\uE8AC", delegate
            {
                string n = Dialogs.Ask(this, "Nombre del equipo", h.Name, "Guardar", x => x == "" ? "Escribe un nombre." : null);
                if (n != null) { h.Name = n; shell.Book.Save(); RefreshHosts(); }
            }));
            if (h.Password != "") m.Items.Add(Ui.Item("Olvidar la contraseña", "\uE72E", delegate { h.Password = ""; shell.Book.Save(); RefreshHosts(); }));
            m.Items.Add(Ui.Item("Quitar de la lista", "\uE74D", delegate { shell.Book.Hosts.Remove(h); shell.Book.Save(); RefreshHosts(); }));
            return m;
        }

        UIElement Card(string name, string line, string addresses, bool near, Func<ContextMenu> menu, Func<SavedHost> host)
        {
            var g = new Grid();
            foreach (GridLength w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            var badge = new Border(); badge.Width = badge.Height = 38; badge.CornerRadius = new CornerRadius(9); badge.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
            badge.Child = Ui.Glyph("\uE7F4", 17, "Accent");
            g.Children.Add(badge);
            var texts = new StackPanel(); texts.VerticalAlignment = VerticalAlignment.Center; texts.Margin = new Thickness(12, 0, 6, 0);
            var t = new TextBlock(); t.Text = name; t.FontWeight = FontWeights.SemiBold; t.TextTrimming = TextTrimming.CharacterEllipsis; if (name.Length > 16) t.ToolTip = name;
            texts.Children.Add(t);
            var second = new StackPanel(); second.Orientation = Orientation.Horizontal; second.Margin = new Thickness(0, 2, 0, 0);
            if (near) { var dot = new Ellipse(); dot.Width = dot.Height = 7; dot.Margin = new Thickness(0, 2, 6, 0); dot.SetResourceReference(Shape.FillProperty, "Good"); dot.ToolTip = "Encendido y con Puente abierto"; second.Children.Add(dot); }
            TextBlock d = Ui.Text(line, "Small"); d.TextWrapping = TextWrapping.NoWrap; d.TextTrimming = TextTrimming.CharacterEllipsis;
            if (addresses != "" && addresses != line) d.ToolTip = addresses;
            second.Children.Add(d); texts.Children.Add(second);
            Grid.SetColumn(texts, 1); g.Children.Add(texts);

            var b = new Button(); b.SetResourceReference(StyleProperty, "CardButton"); b.Content = g; b.Width = 292; b.Margin = new Thickness(0, 0, 10, 10);
            AutomationProperties.SetName(b, "Conectar con " + name + ", " + line);
            b.Click += delegate { shell.Connect(host()); };
            Button files = Small("\uE8B7", "Copiar archivos con " + name, "Copiar archivos entre los dos equipos. Los que arrastres hasta aquí se le envían.");
            files.Click += delegate(object s, RoutedEventArgs e) { e.Handled = true; shell.Connect(host(), true); };
            Grid.SetColumn(files, 2); g.Children.Add(files);
            b.AllowDrop = true;
            b.DragOver += delegate(object s, DragEventArgs e)
            {
                bool ok = e.Data.GetDataPresent(DataFormats.FileDrop); e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
                if (ok) b.SetResourceReference(BorderBrushProperty, "Accent");
            };
            b.DragLeave += delegate { b.ClearValue(BorderBrushProperty); };
            b.Drop += delegate(object s, DragEventArgs e)
            {
                b.ClearValue(BorderBrushProperty); e.Handled = true;
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null) this.Post(delegate { shell.Send(host(), paths); }); // sin hacer esperar al programa desde el que se arrastra
            };
            if (menu != null)
            {
                Button more = Small("\uE712", "Más opciones para " + name, "Más opciones");
                more.Click += delegate(object s, RoutedEventArgs e) { e.Handled = true; menu().OpenUnder(more); };
                Grid.SetColumn(more, 3); g.Children.Add(more);
                b.ContextMenuOpening += delegate(object s, ContextMenuEventArgs e) { e.Handled = true; ContextMenu m = menu(); m.PlacementTarget = b; m.IsOpen = true; };
                b.ContextMenu = new ContextMenu();
            }
            return b;
        }

        static Button Small(string glyph, string name, string tip) { Button b = Ui.IconButton(glyph, name); b.ToolTip = tip; b.Width = b.Height = b.MinHeight = 32; return b; }
    }
}
