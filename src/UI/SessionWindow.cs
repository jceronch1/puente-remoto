// Ventana de una sesion: pide la contrasena, muestra la pantalla del otro equipo, o solo sus archivos, y ofrece la barra de opciones.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Puente.App;
using Puente.Host;
using Puente.Native;
using Puente.Net;
using Puente.Shared;
using Puente.Viewer;

namespace Puente.UI
{
    public sealed class SessionWindow : Window
    {
        readonly Shell shell;
        readonly SavedHost host;
        readonly VideoSurface surface = new VideoSurface(); // sin usar si solo se quieren los archivos
        readonly DispatcherTimer timer, topTimer;
        readonly FrameworkElement root;
        readonly Border barPlace, bar, videoPlace, popupPlace;
        readonly Popup barPopup, infoPopup;
        readonly StackPanel infoRows = new StackPanel();
        readonly Dictionary<string, TextBlock> infoValues = new Dictionary<string, TextBlock>();
        ViewOptions options;
        RemoteClient client, attached;
        FilesWindow files; // con la pantalla a la vista, los archivos van en otra ventana
        FilesView view;    // sin ella, en esta misma
        readonly List<string> dropped = new List<string>();
        string password = "";
        bool ready, everActive, lost, closing, finished, fullScreen, sized, refreshQueued, menuOpen, fit, typedPassword, extrasPending;
        bool hostFails; // el otro equipo lo intenta sin parar y no consigue enviar video
        WindowState before;
        double barUntil, wakingUntil, rate;
        int systemKeys, keyboardMode;
        volatile bool offered;

        public SavedHost Host { get { return host; } }
        public RemoteClient Client { get { return client; } }
        public VideoSurface Surface { get { return surface; } }
        /// <summary>No abre la pantalla del otro equipo: solo sus carpetas junto a las de este, para copiar de uno a otro.</summary>
        public readonly bool OnlyFiles;
        /// <summary>Con la pantalla ya abierta, los archivos pueden ir por la misma conexion.</summary>
        public bool CanOpenFiles { get { return !OnlyFiles && everActive && client != null && client.Phase != Phase.Ended && client.Host != null && (client.Host.Permissions & Allow.Files) != 0; } }

        public SessionWindow(Shell shell, SavedHost host, bool onlyFiles = false)
        {
            this.shell = shell; this.host = host; OnlyFiles = onlyFiles;
            Settings s = shell.Settings;
            fit = s.FitToWindow; systemKeys = s.SystemKeysMode; keyboardMode = s.KeyboardMode;
            options = new ViewOptions(); options.Fps = s.Fps; options.Quality = (QualityMode)Util.Clamp(s.Quality, 0, 2); options.Audio = s.Audio; options.Clipboard = s.Clipboard;

            ShowTitle(); Width = OnlyFiles ? 1040 : 1100; Height = 760; MinWidth = OnlyFiles ? 760 : 640; MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            root = Ui.Fill(this, "Sesion.xaml");
            barPlace = root.Get<Border>("BarPlace"); bar = root.Get<Border>("Bar"); videoPlace = root.Get<Border>("VideoPlace");
            surface.Visibility = Visibility.Hidden;
            if (OnlyFiles) videoPlace.SetResourceReference(Border.BackgroundProperty, "Bg"); else videoPlace.Child = surface;

            // Barra flotante para la pantalla completa.
            popupPlace = new Border(); popupPlace.CornerRadius = new CornerRadius(0, 0, 10, 10); popupPlace.Margin = new Thickness(16, 0, 16, 18); popupPlace.Width = 760; popupPlace.Padding = new Thickness(0, 2, 0, 2);
            popupPlace.SetResourceReference(Border.BackgroundProperty, "Side");
            var fx = new DropShadowEffect(); fx.BlurRadius = 16; fx.ShadowDepth = 3; fx.Opacity = 0.35; fx.Direction = 270; popupPlace.Effect = fx;
            Ui.Dress(popupPlace);
            barPopup = new Popup(); barPopup.PlacementTarget = root; barPopup.Placement = PlacementMode.Relative; barPopup.AllowsTransparency = true; barPopup.StaysOpen = true; barPopup.Child = popupPlace;

            var infoCard = new Border(); infoCard.CornerRadius = new CornerRadius(10); infoCard.BorderThickness = new Thickness(1); infoCard.Padding = new Thickness(18, 14, 18, 14); infoCard.Margin = new Thickness(8, 4, 8, 14); infoCard.Width = 390;
            infoCard.SetResourceReference(Border.BackgroundProperty, "Card"); infoCard.SetResourceReference(Border.BorderBrushProperty, "Line");
            var fx2 = new DropShadowEffect(); fx2.BlurRadius = 14; fx2.ShadowDepth = 3; fx2.Opacity = 0.22; fx2.Direction = 270; infoCard.Effect = fx2;
            infoCard.Child = infoRows; Ui.Dress(infoCard);
            infoPopup = new Popup(); infoPopup.PlacementTarget = Btn("Info"); infoPopup.Placement = PlacementMode.Bottom; infoPopup.HorizontalOffset = -8; infoPopup.AllowsTransparency = true; infoPopup.StaysOpen = false; infoPopup.Child = infoCard;
            infoPopup.Closed += delegate { FocusVideo(); };

            BuildBar();
            BuildPanel();

            timer = new DispatcherTimer(); timer.Interval = TimeSpan.FromMilliseconds(250); timer.Tick += delegate { Tick(); }; timer.Start();
            topTimer = new DispatcherTimer(); topTimer.Interval = TimeSpan.FromMilliseconds(350);
            topTimer.Tick += delegate { topTimer.Stop(); if (fullScreen && surface.AtTop) ShowBar(1500); };

            surface.Ready += delegate { ready = true; Begin(); };
            if (OnlyFiles) Loaded += delegate { if (!ready) { ready = true; Begin(); } };
            surface.LocalKeyPressed += OnLocalKey;
            surface.TopTouched += delegate { if (fullScreen && !barPopup.IsOpen && !topTimer.IsEnabled) topTimer.Start(); };
            surface.FilesDropped += Send;
            Activated += delegate { FocusVideo(); };
            Closing += OnClosing;
            UpdateBar(); Tick(); // mientras se pide la contrasena no hay conexion: nada que elegir en la barra
        }

        void ShowTitle() { Title = (OnlyFiles ? "Archivos: " : "") + NameOf(host) + " — Puente"; }
        static string NameOf(SavedHost h) { return h.Name != "" ? h.Name : Target.IsId(h.Address) ? Target.FormatId(h.Address) : h.Address; }
        Button Btn(string name) { return root.Get<Button>(name); }
        TextBlock Txt(string name) { return root.Get<TextBlock>(name); }

        // ------------------------------------------------------------ barra

        void BuildBar()
        {
            Label("Screens", "\uE7F4", "Pantalla", "Elegir la pantalla");
            Label("View", "\uE890", "Ver", "Tamaño y calidad de la imagen");
            Label("Actions", "\uE765", "Acciones", "Combinaciones de teclas y otras acciones");
            Label("Files", "\uE8B7", "Archivos", "Copiar archivos entre los dos equipos");
            Label("Close", "\uE711", "Desconectar", "Terminar la sesión");
            foreach (string n in new[] { "BarLine", "Screens", "View", "Actions", "Files", "Full", "Sound" }) root.Get<FrameworkElement>(n).Show(!OnlyFiles);
            Btn("Info").Click += delegate { infoPopup.IsOpen = !infoPopup.IsOpen; };
            Btn("Screens").Click += delegate { Open(ScreensMenu(), Btn("Screens")); };
            Btn("View").Click += delegate { Open(ViewMenu(), Btn("View")); };
            Btn("Actions").Click += delegate { Open(ActionsMenu(), Btn("Actions")); };
            Btn("Files").Click += delegate { OpenFiles(); };
            Btn("Close").Click += delegate { Close(); };
            Btn("Sound").Click += delegate { options.Audio = !options.Audio; SendOptions(); UpdateBar(); FocusVideo(); };
            Btn("Full").Click += delegate { SetFullScreen(!fullScreen); };
            Btn("NoticeButton").Click += delegate { if (client != null) client.RetryNow(); };
            bar.PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; barPopup.IsOpen = false; FocusVideo(); } };
        }

        void Label(string name, string glyph, string text, string tip)
        {
            Button b = Btn(name); b.Content = Ui.Labeled(glyph, text); b.ToolTip = tip; AutomationProperties.SetName(b, text);
        }

        void UpdateBar()
        {
            if (OnlyFiles) return; // solo tiene los detalles y desconectar
            bool active = client != null && client.Phase == Phase.Active;
            Btn("Screens").Show(client != null && client.Screens.Count > 1);
            if (client != null && client.Screens.Count > 1) Label("Screens", "\uE7F4", "Pantalla " + (client.CurrentScreen + 1), "Elegir la pantalla");
            foreach (string n in new[] { "Screens", "View", "Actions" }) Btn(n).IsEnabled = active;
            Btn("Files").IsEnabled = CanOpenFiles;
            bool sound = active && (client.Host.Permissions & Allow.Audio) != 0;
            Btn("Sound").Show(sound);
            Set(Btn("Sound"), options.Audio ? "\uE767" : "\uE74F", options.Audio ? "Silenciar el otro equipo" : "Oír el otro equipo");
            Set(Btn("Full"), fullScreen ? "\uE73F" : "\uE740", (fullScreen ? "Salir de pantalla completa" : "Pantalla completa") + " (Ctrl+Alt+Intro)");
        }
        static void Set(Button b, string glyph, string tip) { b.Content = glyph; b.ToolTip = tip; AutomationProperties.SetName(b, tip); }

        void Open(ContextMenu m, FrameworkElement under)
        {
            menuOpen = true;
            m.Closed += delegate { menuOpen = false; barUntil = Clock.Ms + 600; FocusVideo(); };
            m.OpenUnder(under);
        }

        static MenuItem Heading(string text) { var m = new MenuItem(); m.Header = text; m.SetResourceReference(StyleProperty, "MenuHeading"); return m; }
        static MenuItem Choice(string text, bool on, Action click) { MenuItem m = Ui.Item(text, null, click); m.IsChecked = on; return m; }

        internal ContextMenu ScreensMenu()
        {
            var m = new ContextMenu();
            for (int i = 0; i < client.Screens.Count; i++)
            {
                int n = i; ScreenInfo s = client.Screens[i];
                m.Items.Add(Choice("Pantalla " + (i + 1) + (s.Primary ? " (principal)" : "") + ", " + s.Width + " × " + s.Height, i == client.CurrentScreen, delegate { options.Monitor = n; SendOptions(); }));
            }
            return m;
        }

        internal ContextMenu ViewMenu()
        {
            var m = new ContextMenu();
            m.Items.Add(Choice("Ajustar a la ventana", fit, delegate { SetFit(true); }));
            m.Items.Add(Choice("Tamaño real", !fit, delegate { SetFit(false); }));
            MenuItem full = Choice("Pantalla completa", fullScreen, delegate { SetFullScreen(!fullScreen); }); full.InputGestureText = "Ctrl+Alt+Intro"; m.Items.Add(full);
            m.Items.Add(new Separator());
            m.Items.Add(Heading("Imagen"));
            string[] q = { "Automática", "La mejor posible", "Ligera, gasta menos datos" };
            for (int i = 0; i < 3; i++) { int n = i; m.Items.Add(Choice(q[i], (int)options.Quality == i, delegate { options.Quality = (QualityMode)n; SendOptions(); })); }
            m.Items.Add(new Separator());
            m.Items.Add(Heading("Fluidez máxima"));
            foreach (int f in new[] { 30, 60, 120 }) { int n = f; m.Items.Add(Choice(f + " imágenes por segundo", options.Fps == f, delegate { options.Fps = n; SendOptions(); })); }
            return m;
        }

        internal ContextMenu ActionsMenu()
        {
            var m = new ContextMenu();
            bool control = client.CanControl, service = client.Host.Service;
            MenuItem cad = Ui.Item("Ctrl+Alt+Supr", "\uE72E", CtrlAltDel); cad.InputGestureText = "Ctrl+Alt+Fin"; cad.IsEnabled = control && service;
            if (!service) { cad.ToolTip = "Windows solo lo permite si el servicio de Puente está instalado en el otro equipo."; ToolTipService.SetShowOnDisabled(cad, true); }
            m.Items.Add(cad);
            MenuItem tm = Ui.Item("Administrador de tareas", "\uE9D9", delegate { client.Command(HostCommand.TaskManager); }); tm.IsEnabled = control; m.Items.Add(tm);
            MenuItem lk = Ui.Item("Bloquear el otro equipo", "\uE785", delegate { client.Command(HostCommand.Lock); }); lk.IsEnabled = control; m.Items.Add(lk);
            MenuItem ty = Ui.Item("Escribir el texto copiado", "\uE77F", TypeClipboard); ty.IsEnabled = control; ty.ToolTip = "Lo teclea letra a letra. Útil donde no se puede pegar, como en una contraseña."; m.Items.Add(ty);
            m.Items.Add(Choice("Compartir el portapapeles", options.Clipboard, delegate { options.Clipboard = !options.Clipboard; SendOptions(); }));
            m.Items.Add(new Separator());
            m.Items.Add(Heading("Alt+Tab, tecla Windows y similares"));
            string[] k = { "En el otro equipo solo a pantalla completa", "Siempre en el otro equipo", "Siempre en este" };
            for (int i = 0; i < 3; i++) { int n = i; m.Items.Add(Choice(k[i], systemKeys == i, delegate { systemKeys = n; UpdateKeys(); })); }
            m.Items.Add(new Separator());
            m.Items.Add(Heading("Teclado"));
            string[] l = { "Automático", "Por la posición de las teclas", "Por el carácter escrito" };
            for (int i = 0; i < 3; i++) { int n = i; m.Items.Add(Choice(l[i], keyboardMode == i, delegate { keyboardMode = n; UpdateKeys(); })); }
            return m;
        }

        void SendOptions() { if (client != null) client.SetOptions(options.Copy()); }
        void SetFit(bool value) { fit = value; surface.SetFit(value); }

        void CtrlAltDel() { if (client != null && client.Phase == Phase.Active && client.Host.Service) client.Command(HostCommand.CtrlAltDel); }

        void TypeClipboard()
        {
            string s = "";
            try { s = Clipboard.GetText(); } catch (System.Runtime.InteropServices.COMException) { }
            if (s.Length > 2000) { Dialogs.Tell(this, "Demasiado texto", "Solo se pueden teclear hasta 2000 caracteres de una vez."); return; }
            s = s.Replace("\r\n", "\n");
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\n' || s[i] == '\t') { int vk = s[i] == '\n' ? 0x0D : 0x09, scan = s[i] == '\n' ? 0x1C : 0x0F; client.Key(vk, scan, 0, 0); client.Key(vk, scan, Win32.KEY_UP, 0); }
                else if (s[i] >= ' ') client.Text(s[i].ToString());
            }
        }

        // ------------------------------------------------------------ teclado

        void UpdateKeys()
        {
            surface.Keys.GrabSystem = systemKeys == 1 || (systemKeys == 0 && fullScreen);
            surface.Keys.ByCharacter = keyboardMode == 2 || (keyboardMode == 0 && client != null && client.Host != null && DifferentLayout((int)((long)Win32.GetKeyboardLayout(0) & 0xFFFFFFFF), client.Host.KeyboardLayout));
        }

        /// <summary>Compara la disposicion de las teclas, no el idioma (el espanol tiene dos codigos con el mismo teclado).</summary>
        public static bool DifferentLayout(int a, int b)
        {
            int x = a >> 16 & 0xFFFF, y = b >> 16 & 0xFFFF;
            if (x == 0x040A) x = 0x0C0A;
            if (y == 0x040A) y = 0x0C0A;
            return x != y && x != 0 && y != 0;
        }

        void OnLocalKey(LocalKey k)
        {
            switch (k)
            {
                case LocalKey.FullScreen: SetFullScreen(!fullScreen); break;
                case LocalKey.CtrlAltDel: CtrlAltDel(); break;
                case LocalKey.Toolbar: if (fullScreen) ShowBar(8000); Btn("Info").Focus(); Keyboard.Focus(Btn("Info")); break;
                case LocalKey.WindowsL:
                    // Si Windows ha bloqueado este equipo, era para el; si no, se bloquea el otro.
                    var t = new DispatcherTimer(); t.Interval = TimeSpan.FromMilliseconds(500);
                    t.Tick += delegate { t.Stop(); if (surface.Keys.GrabSystem && IsActive && !Desktop.InputIsOutOfReach() && client != null) client.Command(HostCommand.Lock); };
                    t.Start();
                    break;
            }
        }

        void FocusVideo()
        {
            if (closing || !everActive || surface.Visibility != Visibility.Visible) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { if (IsActive && !menuOpen && !infoPopup.IsOpen && OwnedWindows.Count == 0) surface.TakeFocus(); }));
        }

        // ------------------------------------------------------------ pantalla completa

        internal bool FullScreen { get { return fullScreen; } }
        internal bool BarShown { get { return fullScreen ? barPopup.IsOpen : bar.IsVisible; } }

        internal void SetFullScreen(bool on)
        {
            if (on == fullScreen) return;
            fullScreen = on;
            topTimer.Stop();
            if (on)
            {
                before = WindowState;
                barPlace.Child = null; barPlace.Show(false);
                bar.BorderThickness = new Thickness(0); bar.Background = Brushes.Transparent; popupPlace.Child = bar;
                if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { ShowBar(3500); }));
            }
            else
            {
                barPopup.IsOpen = false; popupPlace.Child = null;
                bar.BorderThickness = new Thickness(0, 0, 0, 1); bar.SetResourceReference(Border.BackgroundProperty, "Side"); barPlace.Child = bar; barPlace.Show(true);
                WindowState = WindowState.Normal; WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanResize; WindowState = before;
            }
            UpdateBar(); UpdateKeys(); FocusVideo();
        }

        void ShowBar(double ms)
        {
            if (!fullScreen) return;
            barUntil = Clock.Ms + ms;
            barPopup.HorizontalOffset = Math.Max(0, (root.ActualWidth - popupPlace.Width - 32) / 2);
            barPopup.IsOpen = true;
        }

        // ------------------------------------------------------------ panel central

        void BuildPanel()
        {
            root.Get<ContentControl>("Spin").Content = Ui.Spinner(38);
            Btn("Again").Click += delegate { if (typedPassword && client != null && client.PasswordRejected) AskPassword(""); else { if (offered) { host.Tag = ""; host.Others.Clear(); offered = false; } Begin(); } };
            Btn("Advice").Click += delegate { if (advice == Advice.Tailscale) shell.ShowSettings(1); else if (shell.AskInternet(this)) Begin(); };
            Btn("Leave").Click += delegate { Close(); };
            Btn("WakeUp").Click += delegate { shell.Wake(host); wakingUntil = Clock.Ms + 150000; Begin(); };
            Btn("Enter").Click += delegate { Submit(); };
            root.Get<PasswordBox>("Secret").KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) Submit(); };
        }

        void Panel(bool busy, string icon, string title, string text)
        {
            surface.Visibility = Visibility.Hidden; if (view != null) view.Root.Show(false);
            root.Get<FrameworkElement>("Panel").Show(true);
            root.Get<FrameworkElement>("Spin").Show(busy);
            Txt("PanelIcon").Show(!busy && icon != null); Txt("PanelIcon").Text = icon ?? "";
            Txt("PanelTitle").Text = title;
            Txt("PanelText").Text = text; Txt("PanelText").Show(text != "");
            root.Get<FrameworkElement>("Form").Show(false);
            root.Get<FrameworkElement>("Buttons").Show(false);
            advice = Advice.None;
        }

        void Offer(string again, bool wake, string leave)
        {
            root.Get<FrameworkElement>("Buttons").Show(true);
            bool tip = advice != Advice.None;
            Btn("Advice").Show(tip); Btn("Advice").Content = advice == Advice.Tailscale ? "Usar Tailscale…" : "Buscarlo por Internet";
            Btn("Again").Show(again != null && !(tip && wake)); Btn("Again").Content = again; Btn("Again").Margin = new Thickness(tip ? 8 : 0, 0, 0, 0);
            Btn("Again").SetResourceReference(StyleProperty, tip ? typeof(Button) : (object)"Primary");
            Btn("WakeUp").Show(wake);
            Btn("Leave").Content = leave; Btn("Leave").Margin = new Thickness(again == null && !wake && !tip ? 0 : 8, 0, 0, 0);
        }
        Advice advice; // que se ofrece para llegar a un equipo que no aparece

        void AskPassword(string error)
        {
            Panel(false, "\uE72E", NameOf(host), "Escribe su contraseña para entrar.");
            root.Get<FrameworkElement>("Form").Show(true);
            Txt("FormError").Text = error; Txt("FormError").Show(error != "");
            PasswordBox p = root.Get<PasswordBox>("Secret");
            p.Password = "";
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { p.Focus(); }));
        }

        void Submit()
        {
            PasswordBox p = root.Get<PasswordBox>("Secret");
            if (p.Password == "") { p.Focus(); return; }
            typedPassword = true;
            Start(p.Password);
            p.Password = "";
        }

        // ------------------------------------------------------------ conexion

        void Begin()
        {
            if (!ready || closing) return;
            if (password == "" && host.Password != "") password = shell.Settings.UnprotectText(host.Password);
            if (password == "") AskPassword(""); else Start(password);
        }

        void Start(string pw)
        {
            password = pw;
            RemoteClient old = client;
            if (old != null) { surface.Attach(null); old.Changed -= OnChanged; client = null; Util.Start("Cierre", ThreadPriority.Normal, old.Dispose); }
            Settings s = shell.Settings; AccessState here = shell.Access.State;
            var a = new RemoteClient.Access();
            a.Address = host.Address; a.Password = pw;
            // El mismo servidor con el que se deja encontrar este equipo; con el servicio, el suyo.
            if (here.Meeting != "") { a.Relay = here.Meeting; a.RelayKey = here.MeetingKey; } else { a.Relay = s.RelayAddress; a.RelayKey = s.UnprotectText(s.RelayKey); }
            a.Internet = s.InternetEnabled || here.InternetEnabled;
            if (host.Tag != "") a.Tag = Convert.FromBase64String(host.Tag);
            string tag = host.Tag;
            if (tag != "") a.Locate = () => Discovery.Locate(tag);
            a.Others = new List<string>(host.Others);
            client = new RemoteClient(a, options.Copy(), surface.Player);
            client.Files.AskReplace = AskReplace;
            client.Changed += OnChanged;
            if (!OnlyFiles)
            {
                surface.Player.SizeChanged = delegate(int w, int h) { this.Post(delegate { FitWindow(w, h); }); };
                surface.Player.Failed = delegate(string why) { this.Post(delegate { Panel(false, "\uE783", "No se puede mostrar la imagen", why); Offer(null, false, "Cerrar"); }); };
                surface.Attach(client);
                surface.SetFit(fit);
            }
            Refresh();
        }

        void OnChanged()
        {
            if (refreshQueued) return;
            refreshQueued = true;
            Dispatcher.BeginInvoke(new Action(delegate { refreshQueued = false; Refresh(); }));
        }

        void Refresh()
        {
            if (closing || client == null) return;
            string name = NameOf(host);
            switch (client.Phase)
            {
                case Phase.Connecting:
                    if (Clock.Ms < wakingUntil) Panel(true, null, "Encendiendo " + name + "…", "Puede tardar un par de minutos. En cuanto responda, se abrirá la sesión.");
                    else Panel(true, null, "Conectando con " + name + "…", "");
                    Offer(null, false, "Cancelar"); break;
                case Phase.Checking: Panel(true, null, "Comprobando la contraseña…", ""); Offer(null, false, "Cancelar"); break;
                case Phase.Waiting: Panel(true, null, "Esperando permiso", "Alguien tiene que aceptar la conexión en la pantalla de " + name + "."); Offer(null, false, "Cancelar"); break;
                case Phase.Active: ShowRemote(); break;
                case Phase.Reconnecting: lost = true; break;
                case Phase.Ended: ShowEnd(); break;
            }
            UpdateBar(); UpdateNotice(); Tick();
        }

        // Ya se ha entrado: a la vista, la pantalla del otro equipo o sus archivos.
        void ShowRemote()
        {
            wakingUntil = 0;
            if (!everActive || extrasPending) { everActive = true; extrasPending = false; Save(); }
            if (OnlyFiles && view == null) { view = new FilesView(NameOf(host)); view.Root.Show(false); videoPlace.Child = view.Root; }
            if (attached != client || lost)
            {
                attached = client; lost = false;
                if (files != null) files.View.Attach(client);
                if (view != null) view.Attach(client);
            }
            if (dropped.Count > 0) this.Post(delegate { Send(new string[0]); });
            UpdateKeys();
            UIElement place = OnlyFiles ? (UIElement)view.Root : surface;
            if (place.Visibility == Visibility.Visible) return;
            root.Get<FrameworkElement>("Panel").Show(false);
            place.Visibility = Visibility.Visible;
            if (OnlyFiles) { Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(view.TakeFocus)); return; }
            surface.RefreshKeys();
            FocusVideo();
        }

        void ShowEnd()
        {
            extrasPending = true;
            if (client.PasswordRejected)
            {
                bool saved = !typedPassword;
                password = "";
                if (saved && host.Password != "") { host.Password = ""; if (shell.Book.Hosts.Contains(host)) shell.Book.Save(); }
                AskPassword(saved ? "La contraseña guardada ya no vale." : client.Detail);
                return;
            }
            if (Clock.Ms < wakingUntil)
            {
                // Aun esta arrancando: se vuelve a probar dentro de unos segundos.
                var t = new DispatcherTimer(); t.Interval = TimeSpan.FromSeconds(4); RemoteClient c = client;
                t.Tick += delegate { t.Stop(); if (!closing && client == c) Start(password); };
                t.Start();
                Panel(true, null, "Encendiendo " + NameOf(host) + "…", "Puede tardar un par de minutos. En cuanto responda, se abrirá la sesión.");
                Offer(null, false, "Cancelar");
                return;
            }
            offered = client.DifferentHost;
            Panel(false, everActive ? "\uE8D8" : "\uE783", everActive ? "Sesión terminada" : "No se ha podido conectar", client.Detail);
            // Se ofrece lo que aun no esta activado: buscarlo por Internet y, si eso no basta, Tailscale.
            if (!everActive) advice = client.Advice == Advice.Internet && Tailscale.Last.State == TailscaleState.NeedsLogin && Tailscale.Last.Built ? Advice.Tailscale : client.Advice;
            Offer(offered ? "Es otro equipo, conectar igualmente" : everActive ? "Volver a conectar" : "Reintentar", !everActive && client.Unreachable && host.Macs.Count > 0, "Cerrar");
            if (offered) { password = ""; host.Password = ""; } // la contrasena guardada era del otro
        }

        // Guarda el equipo en la lista la primera vez que se entra, y lo pone al dia despues.
        void Save()
        {
            HostInfo h = client.Host;
            string tag = client.HostTag == null ? "" : Convert.ToBase64String(client.HostTag);
            List<SavedHost> all = shell.Book.Hosts;
            if (!all.Contains(host))
            {
                SavedHost same = all.Find(x => (tag != "" && x.Tag == tag) || string.Equals(x.Address, host.Address, StringComparison.OrdinalIgnoreCase));
                if (same != null) { host.Name = same.Name; host.Password = same.Password; all.Remove(same); }
                all.Add(host);
            }
            if (host.Name == "" || host.Name == host.Address) host.Name = h.Computer;
            host.Address = client.Address; host.Tag = tag; host.LastUsed = DateTime.Now.ToString("s");
            if (h.Addresses.Count > 0) host.Others = h.Addresses;
            string number = h.Addresses.Find(Target.IsId);
            if (number != null && Target.IsId(host.Address)) host.Address = number; // puede haber cambiado de numero
            if (h.Macs.Count > 0) host.Macs = h.Macs.Select(m => BitConverter.ToString(m)).ToList();
            if (typedPassword) host.Password = root.Get<CheckBox>("Remember").IsChecked == true ? shell.Settings.Protect(password) : "";
            shell.Book.Save();
            shell.HostsChanged();
            ShowTitle();
            BuildInfo(h);
        }

        void FitWindow(int w, int h)
        {
            if (sized || fullScreen || WindowState != WindowState.Normal) { sized = true; return; }
            sized = true;
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source == null) return;
            double s = source.CompositionTarget.TransformToDevice.M11;
            Rect area = SystemParameters.WorkArea;
            double chromeW = ActualWidth - videoPlace.ActualWidth, chromeH = ActualHeight - videoPlace.ActualHeight;
            double k = Math.Min(1, Math.Min((area.Width * 0.92 - chromeW) * s / w, (area.Height * 0.92 - chromeH) * s / h));
            Width = Math.Max(MinWidth, w * k / s + chromeW); Height = Math.Max(MinHeight, h * k / s + chromeH);
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2); Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        }

        // ------------------------------------------------------------ avisos y detalles

        void UpdateNotice()
        {
            string text = null; bool retry = false;
            if (client != null && everActive)
            {
                if (client.Phase == Phase.Reconnecting) { text = "Volviendo a conectar… " + client.Detail; retry = true; }
                else if (client.Phase == Phase.Active && !OnlyFiles)
                {
                    bool service = client.Host.Service;
                    if (hostFails && client.Status != HostStatus.Trouble) text = "Al otro equipo le falla el codificador de vídeo y solo llegan trozos de su pantalla. Pon en él Puente 1.3 o posterior, que sabe seguir con otro.";
                    else switch (client.Status)
                    {
                        case HostStatus.SecureDesktop: text = "El otro equipo muestra una pantalla protegida (bloqueo, inicio de sesión o permiso de administrador)." + (service ? "" : " Para verla desde aquí hace falta instalar en él el servicio de Puente."); break;
                        case HostStatus.NoScreen: text = "El otro equipo no tiene ninguna pantalla conectada."; break;
                        case HostStatus.Trouble: text = "El otro equipo no consigue enviar su pantalla: " + client.StatusText; break;
                        case HostStatus.ControlDenied: text = "La ventana activa del otro equipo se abrió como administrador y Windows no deja manejarla desde aquí. Con el servicio de Puente instalado en él, sí se puede."; break;
                        default: if (!client.CanControl) text = "Solo puedes mirar: el otro equipo no permite usar el ratón ni el teclado."; break;
                    }
                }
            }
            root.Get<FrameworkElement>("Notice").Show(text != null);
            if (text != null) Txt("NoticeText").Text = text;
            Btn("NoticeButton").Show(retry); Btn("NoticeButton").Content = "Probar ahora";
        }

        void Tick()
        {
            if (closing) return;
            bool active = client != null && client.Phase == Phase.Active;
            string color = "Dim", text = NameOf(host);
            if (active)
            {
                double r = client.Rtt;
                color = r < 0 ? "Dim" : r < 60 ? "Good" : r < 150 ? "Warn" : "Bad";
                if (r >= 0) text += "  ·  " + Math.Max(1, Math.Round(r)) + " ms";
            }
            root.Get<Ellipse>("InfoDot").SetResourceReference(Shape.FillProperty, color);
            if (Txt("InfoText").Text != text) Txt("InfoText").Text = text;
            Btn("Info").IsEnabled = active || everActive;
            bool fails = active && surface.Player != null && surface.Player.HostFails;
            if (fails != hostFails) { hostFails = fails; UpdateNotice(); }
            if (infoPopup.IsOpen) UpdateInfo(); else if (client != null) rate = rate * 0.7 + client.TakeRate() * 0.3;
            if (barPopup.IsOpen && !menuOpen && !infoPopup.IsOpen && !popupPlace.IsMouseOver && !bar.IsKeyboardFocusWithin && Clock.Ms > barUntil) barPopup.IsOpen = false;
        }

        void Row(string key, string label)
        {
            var g = new DockPanel(); g.Margin = new Thickness(0, 3, 0, 3);
            TextBlock l = Ui.Text(label, "Small"); l.Width = 158; g.Children.Add(l);
            var v = new TextBlock(); v.TextWrapping = TextWrapping.Wrap; v.FontSize = 13; g.Children.Add(v);
            infoValues[key] = v; infoRows.Children.Add(g);
        }

        void BuildInfo(HostInfo h)
        {
            infoRows.Children.Clear(); infoValues.Clear();
            var t = Ui.Text(h.Computer, "Heading"); infoRows.Children.Add(t);
            TextBlock d = Ui.Text(h.System + (h.User == "" ? "" : ", sesión de " + h.User), "Small"); d.Margin = new Thickness(0, 2, 0, 10); infoRows.Children.Add(d);
            Row("route", "Conexión"); Row("rtt", "Ida y vuelta");
            if (!OnlyFiles) { Row("delay", "De su pantalla a esta"); Row("image", "Imagen"); Row("exact", "Idéntica al original"); }
            Row("rate", "Datos recibidos");
            if (!OnlyFiles) Row("codec", "Vídeo");
        }

        void UpdateInfo()
        {
            if (client == null || infoValues.Count == 0) return;
            rate = rate * 0.7 + client.TakeRate() * 0.3;
            infoValues["route"].Text = client.RouteText + ", cifrada de extremo a extremo";
            infoValues["rtt"].Text = client.Rtt < 0 ? "…" : client.Rtt.ToString("0.0") + " ms";
            infoValues["rate"].Text = rate < 0.1 ? "Casi nada" : rate.ToString("0.0") + " Mb/s";
            if (OnlyFiles) return;
            VideoStats s = surface.Player.Stats();
            infoValues["delay"].Text = s.Fps == 0 ? "Sin cambios en la imagen" : s.LatencyMs.ToString("0") + " ms";
            infoValues["image"].Text = s.Width + " × " + s.Height + ", " + s.Fps + " por segundo" + (s.StreamWidth < s.Width && s.StreamWidth > 0 ? " (reducida por la conexión)" : "");
            infoValues["exact"].Text = Math.Floor(s.ExactShare * 100) + " %";
            infoValues["codec"].Text = "Codifica: " + s.Encoder + "\nDecodifica: " + s.Decoder;
        }

        // ------------------------------------------------------------ archivos

        internal FrameworkElement InfoCard() { UpdateInfo(); return (FrameworkElement)infoPopup.Child; }

        internal FilesWindow OpenFiles()
        {
            if (files == null) { files = new FilesWindow(NameOf(host)); files.View.Attach(client); }
            files.BringUp();
            return files;
        }

        /// <summary>Envia archivos al escritorio del otro equipo; si aun no se ha entrado en el, en cuanto se entre.</summary>
        public void Send(string[] paths)
        {
            dropped.AddRange(paths);
            if (closing || dropped.Count == 0 || client == null || client.Phase != Phase.Active || (OnlyFiles && view == null)) return;
            string[] all = dropped.ToArray(); dropped.Clear();
            if ((client.Host.Permissions & Allow.Files) == 0) { Dialogs.Tell(this, "No se pueden enviar archivos", "En el otro equipo están desactivados."); return; }
            RemoteClient c = client; FilesView v = OnlyFiles ? view : OpenFiles().View;
            Util.Start("Soltar archivos", ThreadPriority.Normal, delegate
            {
                try
                {
                    FileEntry desk = c.Files.List("").Find(e => e.Label == "Escritorio");
                    if (desk == null) throw new IOException("No se encuentra el escritorio del otro equipo.");
                    foreach (string p in all) c.Files.Copy(true, p, desk.Name);
                    this.Post(delegate { v.ShowRemote(desk.Name); });
                }
                catch (IOException e) { this.Post(delegate { Dialogs.Tell(this, "No se pueden enviar los archivos", e.Message); }); }
            });
        }

        // Llega desde el hilo de copias.
        IfExists? AskReplace(CopyJob job, string target)
        {
            int n = -1;
            Dispatcher.Invoke(new Action(delegate
            {
                Window owner = files != null && files.IsVisible ? (Window)files : this;
                n = Dialogs.Choose(owner, "Ya existe «" + System.IO.Path.GetFileName(target) + "»", job.Files > 1 ? "La respuesta vale para todos los archivos de esta copia." : "¿Qué hacemos con el que hay en el destino?", "Reemplazar", "Guardar los dos", "Cancelar la copia");
            }));
            return n == 0 ? IfExists.Replace : n == 1 ? IfExists.KeepBoth : (IfExists?)null;
        }

        // ------------------------------------------------------------ cierre

        void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (finished) return;
            e.Cancel = true;
            if (closing) return;
            if (!shell.Exiting && client != null && client.Files.Jobs.Exists(j => j.State == CopyState.Running || j.State == CopyState.Waiting)
                && !Dialogs.Confirm(this, "Hay copias sin terminar", "Si cierras ahora se quedarán a medias. Podrás continuarlas otro día repitiendo la copia.", "Cerrar")) return;
            closing = true;
            timer.Stop(); topTimer.Stop(); barPopup.IsOpen = false; infoPopup.IsOpen = false;
            if (files != null) files.CloseForGood();
            Hide();
            RemoteClient c = client; VideoPlayer p = surface.Player;
            surface.Attach(null);
            // Cerrar la conexion puede tardar un momento: que no se note en la ventana.
            Util.Start("Fin de sesión", ThreadPriority.Normal, delegate
            {
                if (c != null) c.Dispose();
                if (p != null) p.Dispose();
                Dispatcher.BeginInvoke(new Action(delegate { finished = true; Close(); shell.SessionClosed(this); }));
            });
        }
    }
}
