// Ajustes. Los cambios se guardan y se aplican al momento.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Puente.App;
using Puente.Host;
using Puente.Net;
using Puente.Service;

namespace Puente.UI
{
    public sealed class SettingsWindow : Window
    {
        readonly Shell shell;       // null si se editan los ajustes del servicio
        readonly Settings settings;
        readonly IAccess service;   // en ese caso, el estado del servicio
        readonly FrameworkElement root;
        readonly ListBox nav;
        bool relayBusy, serviceBusy, tailBusy, tailKnown, outdated = Installer.Outdated;
        double tailNext;
        readonly SignIn signIn = new SignIn();
        string relayTest = "", relayColor = "Dim";

        /// <summary>Los ajustes de este usuario.</summary>
        public SettingsWindow(Shell shell) : this(shell, shell.Settings, null) { }
        /// <summary>Los del servicio, que valen para todo el equipo.</summary>
        public SettingsWindow(Settings settings, IAccess service) : this(null, settings, service) { }

        SettingsWindow(Shell shell, Settings settings, IAccess service)
        {
            this.shell = shell; this.settings = settings; this.service = service;
            Title = shell == null ? "Ajustes del servicio de Puente" : "Ajustes — Puente"; Width = 880; Height = 700; MinWidth = 700; MinHeight = 420;
            WindowStartupLocation = shell == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            root = Ui.Fill(this, "Ajustes.xaml");
            nav = root.Get<ListBox>("Nav");
            Section("\uE72E", "Acceso a este equipo", 0); Section("\uE774", "Por Internet", 1);
            if (shell != null) { Section("\uE7F4", "Al conectarme", 2); Section("\uE713", "Programa", 3); }
            nav.SelectionChanged += delegate { ShowPage(); };
            nav.SelectedIndex = 0; ShowPage();

            Switch("AllowControl", () => settings.AllowControl, v => settings.AllowControl = v, true);
            Switch("AllowClipboard", () => settings.AllowClipboard, v => settings.AllowClipboard = v, true);
            Switch("AllowFiles", () => settings.AllowFiles, v => settings.AllowFiles = v, true);
            Switch("AllowAudio", () => settings.AllowAudio, v => settings.AllowAudio = v, true);
            Switch("AskFirst", () => settings.AskFirst, v => settings.AskFirst = v, true);
            Switch("Discoverable", () => settings.Discoverable, v => settings.Discoverable = v, true);
            Switch("OpenRouter", () => settings.OpenRouter, v => settings.OpenRouter = v, true);
            Btn("PermanentSet").Click += delegate { string p = Dialogs.NewPassword(this); if (p != null) { settings.SetPermanentPassword(p); Save(true); Refresh(); } };
            Btn("PermanentRemove").Click += delegate { if (Dialogs.Confirm(this, "¿Quitar la contraseña permanente?", "A partir de ahora solo valdrá la temporal.", "Quitar")) { settings.SetPermanentPassword(""); Save(true); Refresh(); } };
            TextBox port = root.Get<TextBox>("Port");
            port.Text = settings.Port.ToString();
            port.LostKeyboardFocus += delegate { ChangePort(port.Text); };
            port.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) ChangePort(port.Text); };

            Switch("Hub", () => settings.ServerEnabled, v => settings.ServerEnabled = v, true);
            TextBox name = root.Get<TextBox>("HubName");
            name.Text = settings.ServerName;
            name.LostKeyboardFocus += delegate { ChangeHubName(name.Text); };
            name.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) ChangeHubName(name.Text); };
            Btn("HubCopy").Click += delegate { Ui.Copy(Access.State.Invitation); };
            Btn("HubRenew").Click += delegate
            {
                if (!Dialogs.Confirm(this, "¿Cambiar el código?", "Los equipos que ya usan tu servidor dejarán de encontrarlo hasta que les pongas el código nuevo.", "Cambiar")) return;
                if (shell == null) settings.KeepIdentity();
                settings.OwnKey(true); Save(true); Refresh();
            };

            TextBox relay = root.Get<TextBox>("Relay");
            root.Get<CheckBox>("RelayHost").IsChecked = settings.RelayEnabled || settings.RelayAddress == "";
            ShowRelay(new ServerCode(settings.RelayAddress, settings.UnprotectText(settings.RelayKey)));
            DataObject.AddPastingHandler(relay, delegate(object s, DataObjectPastingEventArgs e)
            {
                ServerCode c = ServerCode.Parse(e.DataObject.GetData(DataFormats.UnicodeText) as string);
                if (c == null || c.Key == "") return;
                e.CancelCommand(); ShowRelay(c);
            });
            root.Get<ContentControl>("RelaySpin").Content = Ui.Spinner(18);
            Btn("RelaySave").Click += delegate { SaveRelay(); };
            Btn("InternetService").Click += delegate { ServiceAction(); };
            Switch("Internet", () => settings.InternetEnabled, v => settings.InternetEnabled = v, true);
            CheckBox tail = root.Get<CheckBox>("Tail");
            tail.IsChecked = settings.TailscaleEnabled;
            tail.Click += delegate
            {
                bool leave = tail.IsChecked != true && Access.State.TailState == TailscaleState.Running;
                if (leave && !Dialogs.Confirm(this, "¿Dejar de usar Tailscale?", "Este equipo saldrá de tu cuenta de Tailscale. Si vuelves a activarlo, habrá que iniciar sesión otra vez.", "Dejar de usarlo")) { tail.IsChecked = true; return; }
                settings.TailscaleEnabled = tail.IsChecked == true; Save(true); Refresh();
            };
            Btn("TailLogin").Click += delegate { signIn.Press(this, Access); };

            if (shell != null)
            {
                Choice("Quality", new[] { "Automática", "La mejor posible", "Ligera, gasta menos datos" }, () => settings.Quality, v => settings.Quality = v);
                int[] fps = { 30, 60, 120 };
                Choice("Fps", new[] { "30 por segundo", "60 por segundo", "120 por segundo" }, () => Math.Max(0, Array.IndexOf(fps, settings.Fps)), v => settings.Fps = fps[v]);
                Choice("SystemKeys", new[] { "Al otro, a pantalla completa", "Siempre al otro equipo", "Siempre a este equipo" }, () => settings.SystemKeysMode, v => settings.SystemKeysMode = v);
                Choice("Keyboard", new[] { "Automático", "Por la posición de las teclas", "Por el carácter escrito" }, () => settings.KeyboardMode, v => settings.KeyboardMode = v);
                string[] themes = { "auto", "claro", "oscuro" };
                Choice("Theme", new[] { "Como Windows", "Claro", "Oscuro" }, () => Math.Max(0, Array.IndexOf(themes, settings.Theme)), v => { settings.Theme = themes[v]; Ui.ApplyTheme(settings.Theme); });
                Switch("Fit", () => settings.FitToWindow, v => settings.FitToWindow = v, false);
                Switch("Audio", () => settings.Audio, v => settings.Audio = v, false);
                Switch("Clipboard", () => settings.Clipboard, v => settings.Clipboard = v, false);
                Switch("CloseToTray", () => settings.CloseToTray, v => settings.CloseToTray = v, false);
                Switch("Autostart", () => Autostart.Enabled, v => Autostart.Enabled = v, false);
                root.Get<TextBlock>("About").Text = "Puente " + Program.VersionText + "\nTus ajustes y equipos se guardan en " + settings.Folder;
                Btn("Licenses").Click += delegate { ShowLicenses(); };
                Btn("OpenLog").Click += delegate { try { Process.Start("explorer.exe", "\"" + settings.Folder + "\""); } catch (System.ComponentModel.Win32Exception) { } };
            }
            Btn("ServiceInstall").Click += delegate { ServiceAction(); };
            Btn("ServiceRemove").Click += delegate
            {
                if (Dialogs.Confirm(this, "¿Desinstalar el servicio?", "Solo podrás entrar en este equipo con la sesión iniciada y Puente abierto. Se borran también los ajustes de acceso del servicio.", "Desinstalar")) Elevated("--desinstalar");
            };

            var timer = new DispatcherTimer(); timer.Interval = TimeSpan.FromSeconds(1); timer.Tick += delegate { Refresh(); }; timer.Start();
            Closed += delegate { timer.Stop(); };
            PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) Close(); };
            Refresh();
        }

        Button Btn(string name) { return root.Get<Button>(name); }

        void Section(string glyph, string text, int page)
        {
            var i = new ListBoxItem(); i.Content = Ui.Labeled(glyph, text); i.Tag = page; i.Padding = new Thickness(0); i.MinHeight = 36; AutomationProperties.SetName(i, text);
            nav.Items.Add(i);
        }

        public void Select(int page) { foreach (ListBoxItem i in nav.Items) if ((int)i.Tag == page) nav.SelectedItem = i; }

        void ShowPage()
        {
            var item = nav.SelectedItem as ListBoxItem;
            if (item == null) return;
            for (int i = 0; i < 4; i++) root.Get<FrameworkElement>("Page" + i).Show(i == (int)item.Tag);
            root.Get<ScrollViewer>("Scroll").ScrollToTop();
            if ((int)item.Tag == 1) AskTailscale();
        }

        void Save(bool access)
        {
            if (shell == null) settings.KeepIdentity();
            settings.Save();
            if (access && shell != null) shell.AccessSettingsChanged(false); // el servicio lo nota en el archivo
        }

        IAccess Access { get { return shell != null ? shell.Access : service; } }

        void Switch(string name, Func<bool> get, Action<bool> set, bool access)
        {
            CheckBox c = root.Get<CheckBox>(name);
            c.IsChecked = get();
            c.Click += delegate { set(c.IsChecked == true); Save(access); if (access) Refresh(); };
        }

        void Choice(string name, string[] options, Func<int> get, Action<int> set)
        {
            ComboBox c = root.Get<ComboBox>(name);
            foreach (string o in options) c.Items.Add(o);
            c.SelectedIndex = Util.Clamp(get(), 0, options.Length - 1);
            c.SelectionChanged += delegate { set(c.SelectedIndex); Save(false); };
        }

        // ------------------------------------------------------------ acceso

        void ChangePort(string text)
        {
            TextBlock error = root.Get<TextBlock>("PortError");
            int p;
            if (!int.TryParse(text.Trim(), out p) || p < 1 || p > 65535) { error.Text = "Escribe un número entre 1 y 65535."; error.Show(true); return; }
            error.Show(false);
            if (p == settings.Port) return;
            settings.Port = p; Save(true); Refresh();
        }

        internal void Refresh()
        {
            bool byService = shell != null && shell.Access.Service, installed = Installer.Installed;
            root.Get<FrameworkElement>("AccessBlock").Show(!byService);
            root.Get<FrameworkElement>("ServiceNote").Show(byService);
            root.Get<TextBlock>("ServiceNoteText").Text = "Las conexiones a este equipo las atiende el servicio de Puente. Como valen para todos sus usuarios, sus ajustes se cambian con permiso de administrador.";

            bool has = settings.PermanentVerifier != "";
            root.Get<TextBlock>("PermanentText").Text = has ? "Puesta. Sirve para entrar aunque no haya nadie delante, además de la temporal." : "Sin poner. Ponla para poder entrar cuando no haya nadie que te lea la temporal.";
            Btn("PermanentSet").Content = has ? "Cambiar…" : "Poner contraseña…";
            Btn("PermanentRemove").Show(has);

            TextBlock pe = root.Get<TextBlock>("PortError");
            AccessState st = Access.State;
            if (shell != null && st.Error != "" && !pe.IsVisible) { pe.Text = st.Error; pe.Show(true); }
            else if (pe.Text == "" || (st.Error == "" && !pe.Text.StartsWith("Escribe"))) pe.Show(false);

            root.Get<TextBlock>("ServiceText").Text = shell == null ? "Estos son los ajustes del servicio de Puente en este equipo."
                : installed && outdated ? "El servicio instalado es de otra versión de Puente. Actualízalo para que coincida con este programa."
                : installed ? "El servicio está instalado: puedes entrar aunque nadie haya iniciado sesión, manejar los avisos de administrador y usar Ctrl+Alt+Supr."
                : "Instala el servicio de Puente para poder entrar antes de que alguien inicie sesión, manejar los avisos de administrador y usar Ctrl+Alt+Supr. Windows pedirá permiso de administrador.";
            Btn("ServiceInstall").Show(shell != null); Btn("ServiceInstall").IsEnabled = Btn("ServiceRemove").IsEnabled = Btn("InternetService").IsEnabled = !serviceBusy;
            string action = !installed ? "Instalar el servicio" : outdated ? "Actualizar el servicio" : "Cambiar ajustes de acceso…";
            Btn("ServiceInstall").Content = Ui.Labeled("\uEA18", action); Btn("InternetService").Content = Ui.Labeled("\uEA18", action);
            Btn("ServiceRemove").Show(shell != null && installed);

            // Por Internet. Con el servicio, aqui solo se ve lo que se ha elegido en sus ajustes.
            bool hub = byService ? st.ServerEnabled : settings.ServerEnabled;
            root.Get<FrameworkElement>("InternetNote").Show(byService);
            root.Get<FrameworkElement>("Hub").Show(!byService);
            root.Get<FrameworkElement>("HubBlock").Show(hub);
            if (hub) RefreshHub(st, !byService);
            root.Get<FrameworkElement>("RelayBlock").Show(!hub && (!byService || st.Meeting == ""));
            root.Get<CheckBox>("RelayHost").Show(!byService);
            root.Get<FrameworkElement>("RelaySpin").Show(relayBusy); Btn("RelaySave").IsEnabled = !relayBusy;
            string text = relayTest, color = relayColor;
            if (!relayBusy && st.RelayEnabled && relayColor != "Bad")
            {
                if (st.RelayOnline) { text = "Conectado a tu servidor. Este equipo aparece en él con el número " + Target.FormatId(st.Id) + "."; color = "Good"; }
                else if (st.RelayError != "") { text = st.RelayError; color = "Bad"; }
                else { text = "Conectando con tu servidor…"; color = "Dim"; }
            }
            Say("RelayState", hub ? "" : text, color);

            root.Get<FrameworkElement>("Internet").Show(!byService);
            string how = !st.InternetEnabled ? (byService ? "No está activado." : "") : st.InternetFailed ? "Desde esta red no se llega a la red pública: quizá no la permita. Se seguirá intentando; mientras tanto puedes usar Tailscale."
                : !st.InternetReady ? "Entrando en la red pública…" : st.InternetHard ? "Listo. El router de esta red cambia de puerto con cada conexión, así que desde algunas no se podrá llegar a este equipo. Con Tailscale, sí."
                : "Listo: a este equipo se llega desde Internet con su número.";
            Say("InternetState", how, st.InternetFailed ? "Bad" : st.InternetReady && !st.InternetHard ? "Good" : "Dim");
            AskTailscale(); RefreshTailscale();
            root.Get<FrameworkElement>("RouterBlock").Show(!byService);
            Say("RouterState", !st.RouterEnabled || byService ? "" : st.PublicAddress != "" ? "Abierto. Desde fuera, conecta con " + st.PublicAddress : st.RouterError != "" ? st.RouterError : "Preguntando al router…",
                st.PublicAddress != "" ? "Good" : st.RouterError != "" ? "Bad" : "Dim");
        }

        void Say(string name, string text, string color)
        {
            TextBlock t = root.Get<TextBlock>(name);
            t.Text = text; t.SetResourceReference(TextBlock.ForegroundProperty, color); t.Show(text != "");
        }

        // Se le pregunta de vez en cuando, mientras se mira la pagina: el usuario lo estara instalando o iniciando sesion.
        void AskTailscale()
        {
            if (shell == null || tailBusy || Clock.Ms < tailNext || root.Get<FrameworkElement>("Page1").Visibility != Visibility.Visible) return;
            tailBusy = true;
            Util.Start("Tailscale", ThreadPriority.BelowNormal, delegate
            {
                Tailscale.Read();
                this.Post(delegate { tailBusy = false; tailKnown = true; tailNext = Clock.Ms + 4000; RefreshTailscale(); });
            });
        }

        void RefreshTailscale()
        {
            AccessState st = Access.State; Tailnet t = Tailscale.Last; string text = "", color = "Dim";
            bool byService = shell != null && shell.Access.Service, installed = tailKnown && Tailscale.Installed;
            signIn.Check(this, Access);
            if (installed || (st.TailEnabled && st.TailState == TailscaleState.Running))
            {
                color = "Good";
                List<string> names = (installed ? t.Names : st.TailNames).ConvertAll(n => n.EndsWith(TailscaleNode.Suffix, StringComparison.OrdinalIgnoreCase) ? n.Substring(0, n.Length - TailscaleNode.Suffix.Length) : n).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                text = (installed ? "Ya tienes Tailscale instalado y en marcha en este equipo, y Puente lo usa. " : "En marcha en este equipo. ") + (names.Count == 0 ? "Ahora no hay ningún otro con Windows encendido en tu cuenta." : names.Count == 1 ? "Encendido ahora en tu cuenta: " + names[0] + "."
                    : "Encendidos ahora en tu cuenta: " + string.Join(", ", names.GetRange(0, Math.Min(6, names.Count))) + (names.Count > 6 ? " y " + (names.Count - 6) + " más." : "."));
            }
            else if (!st.TailEnabled) text = byService ? "No está activado." : "";
            else if (st.TailApproval) { text = "Falta que quien administra la cuenta de Tailscale apruebe este equipo."; color = "Bad"; }
            else if (st.TailState == TailscaleState.NeedsLogin) text = "Falta iniciar sesión. Se abrirá la página de Tailscale en el navegador: usa la misma cuenta en todos tus equipos.";
            else if (st.TailError != "") { text = "No se ha podido poner en marcha. " + st.TailError; color = "Bad"; }
            else text = "Poniéndose en marcha…";
            Say("TailscaleState", text, color);
            root.Get<FrameworkElement>("Tail").Show(!byService && (settings.TailscaleEnabled || !installed));
            Btn("TailLogin").Show(!installed && st.TailEnabled && st.TailState == TailscaleState.NeedsLogin && !st.TailApproval);
            root.Get<TextBlock>("TailscaleNote").Text = "Tailscale es de otra empresa, y gratis para uso personal. Cada 180 días pide volver a entrar en la cuenta; se puede evitar en su página web, con «Disable key expiry»."
                + (installed ? " En el equipo al que vayas a entrar sin nadie delante, activa «Run unattended» en las preferencias de Tailscale: si no, se desconecta al reiniciar hasta que alguien inicie sesión." : "");
        }

        void ShowLicenses()
        {
            string path = System.IO.Path.Combine(settings.Folder, "LICENCIAS.txt");
            try { System.IO.File.WriteAllBytes(path, TailscaleNode.Licenses()); Process.Start("notepad.exe", "\"" + path + "\""); }
            catch (System.IO.IOException e) { Dialogs.Tell(this, "No se pueden abrir las licencias", e.Message); }
            catch (UnauthorizedAccessException e) { Dialogs.Tell(this, "No se pueden abrir las licencias", e.Message); }
            catch (System.ComponentModel.Win32Exception) { Dialogs.Tell(this, "No se ha podido abrir el Bloc de notas", "Las licencias están en " + path); }
        }

        void RefreshHub(AccessState st, bool edit)
        {
            string text, color = "Dim", named = edit ? settings.ServerName : "";
            if (st.ServerError != "") { text = "No está en marcha. " + st.ServerError; color = "Bad"; }
            else if (!st.ServerOn) text = "Poniéndose en marcha…";
            else if (st.ServerAddress != "") { text = "En marcha. El router ha abierto el puerto, y la dirección de este PC desde Internet es " + st.ServerAddress + "."; color = "Good"; }
            else if (st.ServerRouterError == "") text = "En marcha. Preguntando al router…";
            else if (st.Invitation != "") text = "En marcha. El puerto " + st.ServerPort + " tienes que haberlo abierto tú en el router, hacia este equipo, porque Puente no ha podido: " + st.ServerRouterError;
            else { text = "En marcha, pero desde Internet aún no se llega a él. " + st.ServerRouterError; color = "Bad"; }
            Say("HubState", text, color);
            root.Get<FrameworkElement>("HubNameBlock").Show(edit); Btn("HubRenew").Show(edit);
            root.Get<TextBox>("HubName").Tag = st.ServerAddress != "" ? st.ServerAddress : "La que diga el router";
            root.Get<FrameworkElement>("HubCodeBlock").Show(st.Invitation != "");
            TextBox code = root.Get<TextBox>("HubCode");
            if (code.Text != st.Invitation) code.Text = st.Invitation;
        }

        void ChangeHubName(string text)
        {
            text = text.Trim();
            string bad = null;
            if (text != "") try { if (Target.Parse(text, RelayWire.DefaultPort).Id != null) bad = "Eso es el número de un equipo. Aquí va un nombre o una dirección IP."; } catch (FormatException e) { bad = e.Message; }
            root.Get<TextBlock>("HubNameError").Text = bad ?? ""; root.Get<TextBlock>("HubNameError").Show(bad != null);
            if (bad != null || text == settings.ServerName) return;
            settings.ServerName = text; Save(true); Refresh();
        }

        void ServiceAction() { Elevated(Installer.Installed && !outdated ? "--ajustes-servicio" : "--instalar \"" + settings.Folder.TrimEnd('\\') + "\""); }

        void Elevated(string arguments)
        {
            serviceBusy = true; Refresh();
            TextBlock error = root.Get<TextBlock>("ServiceError"); error.Text = "";
            Util.Start("Administrador", ThreadPriority.Normal, delegate
            {
                int code = Installer.RunElevated(arguments);
                this.Post(delegate
                {
                    serviceBusy = false; outdated = Installer.Outdated;
                    if (code > 0) error.Text = Installer.Explain(code);
                    shell.ReopenAccess();
                    Refresh();
                });
            });
        }

        // ------------------------------------------------------------ servidor de otro sitio

        void ShowRelay(ServerCode c) { root.Get<TextBox>("Relay").Text = c.Address; root.Get<PasswordBox>("RelayKey").Password = c.Key; }

        void SaveRelay()
        {
            ServerCode typed = ServerCode.Parse(root.Get<TextBox>("Relay").Text);
            if (typed != null) ShowRelay(typed);
            string address = root.Get<TextBox>("Relay").Text.Trim(), key = root.Get<PasswordBox>("RelayKey").Password;
            bool host = root.Get<CheckBox>("RelayHost").IsChecked == true;
            if (address == "")
            {
                settings.RelayAddress = ""; settings.RelayKey = ""; settings.RelayEnabled = false; root.Get<PasswordBox>("RelayKey").Password = "";
                relayTest = "Guardado, sin servidor."; relayColor = "Dim"; Save(true); Refresh(); return;
            }
            try { if (Target.Parse(address, 1).Id != null) throw new FormatException("Ese es el número de un equipo. Aquí va el código o la dirección del servidor."); }
            catch (FormatException e) { relayTest = e.Message; relayColor = "Bad"; Refresh(); return; }
            settings.RelayAddress = address; settings.RelayKey = key == "" ? "" : settings.Protect(key); settings.RelayEnabled = host;
            relayBusy = true; relayTest = "Probando…"; relayColor = "Dim"; Refresh();
            Save(true);
            Util.Start("Prueba del servidor", ThreadPriority.Normal, delegate
            {
                string error = RelayWire.Test(address, key);
                this.Post(delegate
                {
                    relayBusy = false;
                    relayTest = error ?? "Tu servidor responde y la clave es correcta."; relayColor = error == null ? "Good" : "Bad";
                    Refresh();
                });
            });
        }
    }
}
