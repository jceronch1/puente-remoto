// Archivos: este equipo a la izquierda, el otro a la derecha, y debajo la cola de copias.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Puente.Shared;
using Puente.Viewer;

namespace Puente.UI
{
    /// <summary>Una linea de la lista de archivos.</summary>
    public sealed class FileRow
    {
        public FileEntry Entry { get; set; }
        public string Icon { get; set; }
        public string Name { get; set; }
        public string Date { get; set; }
        public string Size { get; set; }
        public override string ToString() { return Name; } // lo que leen los lectores de pantalla y la busqueda por teclado
    }

    /// <summary>Los archivos en su propia ventana, al lado de la que muestra la pantalla del otro equipo.</summary>
    public sealed class FilesWindow : Window
    {
        public readonly FilesView View;
        bool forGood;

        public FilesWindow(string remoteName)
        {
            Title = "Archivos: " + remoteName + " — Puente"; Width = 1040; Height = 700; MinWidth = 760; MinHeight = 440;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            View = new FilesView(remoteName); Content = View.Root; Ui.Prepare(this);
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e) { if (!forGood) { e.Cancel = true; Hide(); } }; // las copias siguen
        }

        public void CloseForGood() { forGood = true; Close(); }
    }

    /// <summary>Las dos carpetas y la cola de copias, para ponerlas dentro de una ventana.</summary>
    public sealed class FilesView
    {
        const string Format = "Puente.Archivos";
        public readonly FrameworkElement Root = Ui.Load("Archivos.xaml");
        readonly Pane local, remote;
        readonly StackPanel jobsPanel;
        readonly Dictionary<CopyJob, JobRow> rows = new Dictionary<CopyJob, JobRow>();
        readonly DispatcherTimer timer;
        readonly HashSet<CopyJob> reloaded = new HashSet<CopyJob>();
        RemoteClient client;

        Window Window { get { return System.Windows.Window.GetWindow(Root); } }

        public FilesView(string remoteName)
        {
            jobsPanel = Root.Get<StackPanel>("Jobs");
            // En una ventana baja, las copias no deben dejar sin sitio a las carpetas.
            Root.SizeChanged += delegate { Root.Get<ScrollViewer>("JobsBox").MaxHeight = Util.Clamp(Root.ActualHeight * 0.25, 62, 170); };
            local = new Pane(this, false, "Este equipo"); remote = new Pane(this, true, remoteName);
            Root.Get<ContentControl>("Left").Content = local.Root; Root.Get<ContentControl>("Right").Content = remote.Root;
            Root.Get<Button>("Send").Click += delegate { Copy(local, remote); };
            Root.Get<Button>("Bring").Click += delegate { Copy(remote, local); };
            Root.Get<Button>("Clear").Click += delegate { if (client != null) client.Files.ClearFinished(); UpdateJobs(); };
            timer = new DispatcherTimer(); timer.Interval = TimeSpan.FromMilliseconds(250); timer.Tick += delegate { UpdateJobs(); };
            Root.IsVisibleChanged += delegate { if (Root.IsVisible) timer.Start(); else timer.Stop(); };
            UpdateJobs();
            local.Go("");
        }

        /// <summary>Se acaba de entrar en el otro equipo, o de volver a el: sus carpetas se leen de nuevo.</summary>
        public void Attach(RemoteClient c) { if (c != client) reloaded.Clear(); client = c; remote.Go(remote.Path ?? ""); }
        public void ShowRemote(string path) { remote.Go(path); }
        public void TakeFocus() { local.Root.Get<ListBox>("List").Focus(); }

        // ------------------------------------------------------------ copias

        void Copy(Pane from, Pane to)
        {
            List<string> paths = from.Selection();
            if (paths.Count == 0) { Dialogs.Tell(Window, "Nada seleccionado", "Marca primero en la lista de «" + from.Name + "» lo que quieras copiar."); return; }
            Copy(from.Remote, paths, to);
        }

        void Copy(bool fromRemote, IList<string> paths, Pane to)
        {
            if (client == null) return;
            if (string.IsNullOrEmpty(to.Path)) { Dialogs.Tell(Window, "Elige una carpeta de destino", "Abre en «" + to.Name + "» la carpeta donde quieras dejar la copia."); return; }
            foreach (string p in paths) client.Files.Copy(!fromRemote, p, to.Path);
            UpdateJobs();
        }

        sealed class JobRow
        {
            public readonly DockPanel Root = new DockPanel();
            readonly TextBlock icon, name, state; readonly ProgressBar bar; readonly Button act;
            public JobRow(CopyJob j, FilesView w)
            {
                Root.Margin = new Thickness(0, 5, 0, 5);
                icon = Ui.Glyph(j.Upload ? "\uE898" : "\uE896", 15, "Accent"); icon.Margin = new Thickness(2, 0, 14, 0); icon.ToolTip = j.Upload ? "Hacia el otro equipo" : "Hacia este equipo";
                Root.Children.Add(icon);
                act = Ui.IconButton("\uE711", "Cancelar"); act.Width = act.Height = 30; act.MinHeight = 30; act.FontSize = 12; act.Margin = new Thickness(10, 0, 0, 0); DockPanel.SetDock(act, Dock.Right);
                act.Click += delegate { if (j.State == CopyState.Failed || j.State == CopyState.Cancelled) w.client.Files.Retry(j); else w.client.Files.Cancel(j); w.UpdateJobs(); };
                Root.Children.Add(act);
                var g = new Grid(); g.VerticalAlignment = VerticalAlignment.Center; g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                name = new TextBlock(); name.TextTrimming = TextTrimming.CharacterEllipsis; name.Margin = new Thickness(0, 0, 14, 0); g.Children.Add(name);
                state = Ui.Text("", "Small"); state.TextTrimming = TextTrimming.CharacterEllipsis; state.TextWrapping = TextWrapping.NoWrap; Grid.SetColumn(state, 1); g.Children.Add(state);
                g.SizeChanged += delegate { state.MaxWidth = g.ActualWidth * 0.7; }; // un motivo largo no debe tapar el nombre
                bar = new ProgressBar(); bar.Maximum = 1; bar.Margin = new Thickness(0, 5, 0, 0); Grid.SetRow(bar, 1); Grid.SetColumnSpan(bar, 2); g.Children.Add(bar);
                Root.Children.Add(g);
            }
            public void Update(CopyJob j)
            {
                name.Text = j.Name + (j.Files > 1 ? ", " + j.FilesDone + " de " + j.Files + " archivos" : ""); name.ToolTip = j.Source + "\n→ " + j.Target;
                state.ToolTip = j.State != CopyState.Failed ? null : j.Failures.Count == 0 ? j.Error : string.Join("\n", j.Failures.Take(15)) + (j.Failures.Count > 15 ? "\ny " + (j.Failures.Count - 15) + " más" : "");
                bool running = j.State == CopyState.Running;
                bar.Show(running); bar.Value = j.Total > 0 ? (double)j.Done / j.Total : 0;
                bool again = j.State == CopyState.Failed || j.State == CopyState.Cancelled;
                act.Show(j.State != CopyState.Done);
                act.Content = again ? "\uE72C" : "\uE711"; act.ToolTip = again ? "Volver a intentarlo" : "Cancelar"; AutomationProperties.SetName(act, (string)act.ToolTip + ": " + j.Name);
                state.SetResourceReference(TextBlock.ForegroundProperty, j.State == CopyState.Failed ? "Bad" : j.State == CopyState.Done ? "Good" : "Dim");
                switch (j.State)
                {
                    case CopyState.Waiting: state.Text = j.Error != "" ? j.Error : "En espera"; break;
                    case CopyState.Running:
                        string left = j.BytesPerSecond > 1 && j.Total > j.Done ? ", quedan " + Util.Duration((j.Total - j.Done) / j.BytesPerSecond) : "";
                        state.Text = j.Total == 0 ? "Preparando…" : Util.Size(j.Done) + " de " + Util.Size(j.Total) + (j.BytesPerSecond > 1 ? " a " + Util.Size(j.BytesPerSecond) + "/s" : "") + left; break;
                    case CopyState.Done: state.Text = j.Total == 0 ? "Copiado" : "Copiado, " + Util.Size(j.Total); break;
                    case CopyState.Failed: state.Text = j.Error; break;
                    case CopyState.Cancelled: state.Text = "Cancelado"; break;
                }
            }
        }

        void UpdateJobs()
        {
            List<CopyJob> all = client == null ? new List<CopyJob>() : client.Files.Jobs;
            foreach (CopyJob old in rows.Keys.Where(k => !all.Contains(k)).ToList()) { jobsPanel.Children.Remove(rows[old].Root); rows.Remove(old); }
            foreach (CopyJob j in all)
            {
                JobRow r;
                if (!rows.TryGetValue(j, out r)) { rows[j] = r = new JobRow(j, this); jobsPanel.Children.Add(r.Root); }
                r.Update(j);
                // Al terminar una copia, la carpeta de destino se vuelve a leer si esta a la vista.
                bool over = j.State == CopyState.Done || j.State == CopyState.Failed;
                if (!over) reloaded.Remove(j);
                else if (reloaded.Add(j)) { Pane p = j.Upload ? remote : local; if (string.Equals(p.Path, j.Target, StringComparison.OrdinalIgnoreCase)) p.Go(p.Path); }
            }
            Root.Get<FrameworkElement>("Queue").Show(all.Count > 0);
            Root.Get<Button>("Clear").IsEnabled = all.Exists(j => j.State != CopyState.Running && j.State != CopyState.Waiting);
        }

        // ------------------------------------------------------------ una carpeta

        sealed class Pane
        {
            readonly FilesView owner;
            readonly ListBox list;
            readonly TextBox address;
            readonly TextBlock empty;
            readonly FrameworkElement hint;
            List<FileEntry> entries = new List<FileEntry>();
            int serial, sort; bool descending;
            Point down; bool mayDrag; FileRow clicked;

            public readonly bool Remote;
            public readonly string Name;
            public readonly FrameworkElement Root;
            /// <summary>Carpeta a la vista; "" es la lista de unidades.</summary>
            public string Path { get; private set; }

            public Pane(FilesView owner, bool remote, string name)
            {
                this.owner = owner; Remote = remote; Name = name;
                Root = Ui.Load("Carpeta.xaml");
                list = Root.Get<ListBox>("List"); address = Root.Get<TextBox>("Path"); empty = Root.Get<TextBlock>("Empty"); hint = Root.Get<FrameworkElement>("DropHint");
                Root.Get<TextBlock>("Title").Text = name;
                AutomationProperties.SetName(list, "Archivos de " + name);
                Root.Get<Button>("Up").Click += delegate { Up(); };
                Root.Get<Button>("Reload").Click += delegate { Go(Path ?? ""); };
                Root.Get<Button>("New").Click += delegate { NewFolder(); };
                SortButton("ByName", 0); SortButton("ByDate", 1); SortButton("BySize", 2); SortLabels();
                address.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { Go(address.Text.Trim().Trim('"')); list.Focus(); } if (e.Key == Key.Escape) address.Text = Path; };
                list.MouseDoubleClick += delegate(object s, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) != null) OpenSelected(); };
                list.PreviewKeyDown += OnKey;
                list.PreviewMouseLeftButtonDown += OnDown; list.PreviewMouseMove += OnMove; list.PreviewMouseLeftButtonUp += OnUp;
                list.ContextMenu = new ContextMenu();
                list.ContextMenuOpening += delegate(object s, ContextMenuEventArgs e) { FillMenu(list.ContextMenu); };
                list.DragOver += OnDragOver; list.DragLeave += delegate { hint.Show(false); }; list.Drop += OnDrop;
            }

            void SortButton(string name, int by) { Root.Get<Button>(name).Click += delegate { if (sort == by) descending = !descending; else { sort = by; descending = by != 0; } SortLabels(); Fill(); }; }
            void SortLabels()
            {
                string[] n = { "ByName", "ByDate", "BySize" }, t = { "Nombre", "Modificado", "Tamaño" };
                for (int i = 0; i < 3; i++) Root.Get<Button>(n[i]).Content = t[i] + (sort == i ? descending ? " ↓" : " ↑" : "");
            }

            // -------------------------------------------------------- lectura

            public void Go(string path)
            {
                int mine = ++serial;
                RemoteClient c = owner.client;
                if (Remote && c == null) return;
                if (path != Path) { list.ItemsSource = null; empty.Text = "Leyendo…"; }
                Util.Start("Carpeta", ThreadPriority.Normal, delegate
                {
                    List<FileEntry> got = null; string error = null;
                    try { got = Remote ? c.Files.List(path) : path == "" ? Folders.Roots() : Folders.Read(System.IO.Path.GetFullPath(path)); }
                    catch (Exception e) { error = FileText.Describe(e); }
                    owner.Root.Post(delegate
                    {
                        if (mine != serial) return;
                        if (got == null) { entries = new List<FileEntry>(); Path = path; address.Text = path; Fill(); empty.Text = error; return; }
                        Path = path; address.Text = path; entries = got; Fill();
                    });
                });
            }

            void Fill()
            {
                var selected = new HashSet<string>(list.SelectedItems.Cast<FileRow>().Select(r => r.Entry.Name));
                IEnumerable<FileEntry> all = entries;
                // Las carpetas van siempre delante; por nombre se respeta el orden natural en que llegan.
                if (Path != "")
                {
                    if (sort == 0 && descending) all = entries.Where(e => e.Folder).Reverse().Concat(entries.Where(e => !e.Folder).Reverse());
                    if (sort == 1) all = descending ? entries.OrderByDescending(e => e.Folder).ThenByDescending(e => e.Modified) : entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Modified);
                    if (sort == 2) all = descending ? entries.OrderByDescending(e => e.Folder).ThenByDescending(e => e.Size) : entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Size);
                }
                List<FileRow> rows = all.Select(Row).ToList();
                list.ItemsSource = rows;
                foreach (FileRow r in rows) if (selected.Contains(r.Entry.Name)) list.SelectedItems.Add(r);
                empty.Text = rows.Count == 0 ? "Carpeta vacía" : "";
                Root.Get<Button>("Up").IsEnabled = !string.IsNullOrEmpty(Path);
                Root.Get<Button>("New").IsEnabled = !string.IsNullOrEmpty(Path);
            }

            static FileRow Row(FileEntry e)
            {
                var r = new FileRow(); r.Entry = e;
                r.Name = e.Label != "" ? e.Label : e.Name;
                bool drive = e.Label != "" && e.Name.Length <= 3;
                r.Icon = drive ? "\uEDA2" : e.Label == "Escritorio" ? "\uE8FC" : e.Label == "Descargas" ? "\uE896" : e.Label == "Documentos" ? "\uE8A5" : e.Label == "Imágenes" ? "\uE91B" : e.Label == "Vídeos" ? "\uE714" : e.Folder ? "\uE8B7" : Icon(e.Name);
                r.Size = drive ? Util.Size(e.Size) + " libres" : e.Folder ? "" : Util.Size(e.Size);
                r.Date = e.Modified > 0 ? new DateTime(e.Modified, DateTimeKind.Utc).ToLocalTime().ToString("dd/MM/yyyy HH:mm") : "";
                if (drive) { r.Date = r.Size; r.Size = ""; }
                return r;
            }

            static string Icon(string name)
            {
                switch ((System.IO.Path.GetExtension(name) ?? "").ToLowerInvariant())
                {
                    case ".jpg": case ".jpeg": case ".png": case ".gif": case ".bmp": case ".webp": case ".heic": case ".tif": case ".tiff": case ".svg": return "\uE91B";
                    case ".mp4": case ".mkv": case ".avi": case ".mov": case ".webm": case ".wmv": return "\uE714";
                    case ".mp3": case ".wav": case ".flac": case ".ogg": case ".m4a": case ".wma": return "\uE8D6";
                    case ".zip": case ".7z": case ".rar": case ".gz": case ".tar": return "\uF012";
                    case ".exe": case ".msi": return "\uE7B8";
                    default: return "\uE8A5";
                }
            }

            string Full(FileEntry e) { return Path == "" ? e.Name : System.IO.Path.Combine(Path, e.Name); }
            public List<string> Selection() { return list.SelectedItems.Cast<FileRow>().Select(r => Full(r.Entry)).ToList(); }

            void Up() { if (!string.IsNullOrEmpty(Path)) Go(System.IO.Path.GetDirectoryName(Path.Length > 3 ? Path.TrimEnd('\\') : Path) ?? ""); }

            // -------------------------------------------------------- acciones

            void OpenSelected()
            {
                var r = list.SelectedItem as FileRow;
                if (r == null) return;
                if (r.Entry.Folder) Go(Full(r.Entry));
                else owner.Copy(Remote, new[] { Full(r.Entry) }, Remote ? owner.local : owner.remote);
            }

            void OnKey(object s, KeyEventArgs e)
            {
                switch (e.Key)
                {
                    case Key.Enter: OpenSelected(); break;
                    case Key.Back: Up(); break;
                    case Key.F5: Go(Path ?? ""); break;
                    case Key.F2: Rename(); break;
                    case Key.Delete: Delete(); break;
                    default: return;
                }
                e.Handled = true;
            }

            void FillMenu(ContextMenu m)
            {
                m.Items.Clear();
                List<string> sel = Selection();
                bool folder = !string.IsNullOrEmpty(Path);
                if (sel.Count > 0)
                {
                    if (sel.Count == 1 && ((FileRow)list.SelectedItem).Entry.Folder) m.Items.Add(Ui.Item("Abrir", "\uE838", OpenSelected));
                    if (folder) m.Items.Add(Ui.Item(Remote ? "Traer a este equipo" : "Enviar al otro equipo", Remote ? "\uE896" : "\uE898", delegate { owner.Copy(this, Remote ? owner.local : owner.remote); }));
                    if (folder) { m.Items.Add(new Separator()); if (sel.Count == 1) m.Items.Add(Ui.Item("Cambiar nombre…", "\uE8AC", Rename)); m.Items.Add(Ui.Item("Mover a la papelera", "\uE74D", Delete)); m.Items.Add(new Separator()); }
                }
                if (folder) m.Items.Add(Ui.Item("Nueva carpeta…", "\uE8F4", NewFolder));
                m.Items.Add(Ui.Item("Actualizar", "\uE72C", delegate { Go(Path ?? ""); }));
            }

            // Hace algo que puede tardar o fallar y vuelve a leer la carpeta.
            void Do(string title, Action action)
            {
                Util.Start("Archivos", ThreadPriority.Normal, delegate
                {
                    string error = null;
                    try { action(); } catch (Exception e) { error = FileText.Describe(e); }
                    owner.Root.Post(delegate { if (error != null) Dialogs.Tell(owner.Window, title, error); Go(Path); });
                });
            }

            static string CheckName(string n) { return FileText.ValidName(n) ? null : "Ese nombre no es válido: no puede llevar \\ / : * ? \" < > |"; }

            void NewFolder()
            {
                if (string.IsNullOrEmpty(Path)) return;
                string n = Dialogs.Ask(owner.Window, "Nueva carpeta en «" + Name + "»", "", "Crear", CheckName);
                if (n == null) return;
                string full = System.IO.Path.Combine(Path, n); RemoteClient c = owner.client;
                Do("No se ha podido crear la carpeta", delegate { if (Remote) c.Files.MakeFolder(full); else Directory.CreateDirectory(full); });
            }

            void Rename()
            {
                var r = list.SelectedItem as FileRow;
                if (r == null || string.IsNullOrEmpty(Path) || list.SelectedItems.Count != 1) return;
                string n = Dialogs.Ask(owner.Window, "Cambiar nombre", r.Entry.Name, "Cambiar", CheckName);
                if (n == null || n == r.Entry.Name) return;
                string from = Full(r.Entry), to = System.IO.Path.Combine(Path, n); RemoteClient c = owner.client;
                Do("No se ha podido cambiar el nombre", delegate { if (Remote) c.Files.Rename(from, n); else if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); });
            }

            void Delete()
            {
                List<string> sel = Selection();
                if (sel.Count == 0 || string.IsNullOrEmpty(Path)) return;
                string what = sel.Count == 1 ? "«" + System.IO.Path.GetFileName(sel[0]) + "»" : sel.Count + " elementos";
                if (!Dialogs.Confirm(owner.Window, "¿Mover " + what + " a la papelera?", "Está en «" + Name + "». Se podrá recuperar desde la papelera de ese equipo.", "Mover a la papelera")) return;
                RemoteClient c = owner.client;
                Do("No se ha podido eliminar", delegate { foreach (string p in sel) if (Remote) c.Files.Delete(p); else Folders.Recycle(p); });
            }

            // -------------------------------------------------------- arrastrar

            static FileRow RowAt(object source)
            {
                var d = source as DependencyObject;
                while (d != null && !(d is ListBoxItem)) d = d is Visual ? VisualTreeHelper.GetParent(d) : d is FrameworkContentElement ? ((FrameworkContentElement)d).Parent : null;
                return d == null ? null : ((ListBoxItem)d).Content as FileRow;
            }

            void OnDown(object s, MouseButtonEventArgs e)
            {
                clicked = RowAt(e.OriginalSource); mayDrag = clicked != null && !string.IsNullOrEmpty(Path); down = e.GetPosition(list);
                // Sobre algo ya marcado, la seleccion no cambia hasta soltar: asi se pueden arrastrar varios.
                if (mayDrag && e.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None && list.SelectedItems.Contains(clicked) && list.SelectedItems.Count > 1) { list.Focus(); e.Handled = true; }
                else clicked = null;
            }

            void OnUp(object s, MouseButtonEventArgs e) { if (clicked != null) { list.SelectedItems.Clear(); list.SelectedItem = clicked; } clicked = null; mayDrag = false; }

            void OnMove(object s, MouseEventArgs e)
            {
                if (!mayDrag || e.LeftButton != MouseButtonState.Pressed) return;
                Vector d = e.GetPosition(list) - down;
                if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance * 1.5 && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 1.5) return;
                List<string> sel = Selection();
                if (sel.Count == 0) return;
                mayDrag = false; clicked = null;
                var data = new DataObject();
                data.SetData(Format, new[] { Remote ? "1" : "0" }.Concat(sel).ToArray());
                if (!Remote) data.SetData(DataFormats.FileDrop, sel.ToArray()); // los de aqui tambien se pueden soltar en el Explorador
                DragDrop.DoDragDrop(list, data, DragDropEffects.Copy);
            }

            // Desde donde viene lo que se arrastra: 1 el otro equipo, 0 este, -1 no sirve.
            static int Origin(IDataObject d)
            {
                var a = d.GetDataPresent(Format) ? d.GetData(Format) as string[] : null;
                return a != null && a.Length > 1 ? a[0] == "1" ? 1 : 0 : d.GetDataPresent(DataFormats.FileDrop) ? 0 : -1;
            }

            void OnDragOver(object s, DragEventArgs e)
            {
                int o = Origin(e.Data);
                bool ok = o >= 0 && (o == 1) != Remote && !string.IsNullOrEmpty(Path);
                e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
                hint.Show(ok);
            }

            void OnDrop(object s, DragEventArgs e)
            {
                hint.Show(false);
                int o = Origin(e.Data);
                if (o < 0 || (o == 1) == Remote) return;
                var own = e.Data.GetDataPresent(Format) ? e.Data.GetData(Format) as string[] : null;
                string[] paths = own != null ? own.Skip(1).ToArray() : e.Data.GetData(DataFormats.FileDrop) as string[];
                e.Handled = true;
                if (paths != null) owner.Copy(o == 1, paths, this);
            }
        }
    }
}
