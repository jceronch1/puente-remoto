// Una sesion de control remoto vista desde el equipo controlado.
using System;
using System.IO;
using System.Text;
using System.Threading;
using Puente.App;
using Puente.Audio;
using Puente.Native;
using Puente.Net;
using Puente.Service;
using Puente.Shared;
using Puente.Video;

namespace Puente.Host
{
    public sealed class HostSession
    {
        const double SilenceMs = 12000;

        readonly HostServer server;
        readonly Channel channel;
        readonly object gate = new object();
        readonly Timer watchdog;
        ViewOptions options = new ViewOptions();
        ScreenSender screen;
        InputInjector input;
        ClipboardSync clipboard;
        FileService files;
        AudioSender audio;
        LinkMeter link;
        bool started, open, ended;
        double viewerRtt = -1;

        public readonly string Address;
        public readonly bool Relayed;
        public readonly DateTime Since = DateTime.Now;
        public string ViewerName { get; private set; }
        /// <summary>Solo ha pedido los archivos: ni ve la pantalla ni usa el raton, y no se la quita a quien la vea.</summary>
        public bool FilesOnly { get; private set; }
        /// <summary>Identifica la ventana de archivos del visor: si vuelve tras un corte, sustituye a su conexion anterior.</summary>
        public string ViewerKey { get; private set; }
        /// <summary>Verdadero cuando ya ha entrado (y no solo espera permiso).</summary>
        public bool Open { get { return open; } }
        public bool Ended { get { return ended; } }

        public HostSession(HostServer server, Channel channel, string address, bool relayed)
        {
            this.server = server; this.channel = channel; Address = address; Relayed = relayed;
            ViewerName = ViewerKey = "";
            watchdog = new Timer(delegate { if (Clock.Ms - channel.LastReceive > SilenceMs) { Log.Warn("El visor no da señales"); channel.Close(); } });
        }

        public void Start()
        {
            channel.Start("Equipo", OnMessage, OnClosed);
            watchdog.Change(1000, 1000);
        }

        // ------------------------------------------------------------ mensajes

        void OnMessage(Packet p)
        {
            Reader r = p.Read();
            if (!started)
            {
                if (p.Type == Msg.Ping) { Pong(r); return; }
                if (p.Type != Msg.Start) throw new InvalidDataException("Se esperaba el inicio de la sesión");
                started = true;
                ViewerName = Clean(r.Str(256));
                int wants = r.U8();
                options = ViewOptions.Read(r);
                FilesOnly = (wants & 4) != 0;
                if (FilesOnly) ViewerKey = BitConverter.ToString(r.Raw(8));
                Begin((wants & 2) != 0);
                return;
            }
            switch (p.Type)
            {
                case Msg.Ping: Pong(r); return;
                case Msg.Options: Apply(ViewOptions.Read(r)); return;
            }
            if (!open) return;
            Allow allowed = server.Settings.Permissions;
            switch (p.Type)
            {
                case Msg.Ack: if (screen != null) { uint s = r.U32(); screen.Acked(s, r.U16() / 20.0); } break;
                case Msg.NeedKey: if (screen != null) screen.NeedKey(); break;
                case Msg.Clipboard: if (clipboard != null && (allowed & Allow.Clipboard) != 0) clipboard.Receive(p); break;
                case Msg.FileRequest: case Msg.FileData: case Msg.FileReply: if ((allowed & Allow.Files) != 0) files.Handle(p); else files.Refuse(p); break;
                default: if (input != null && (allowed & Allow.Control) != 0) Control(p.Type, r); break;
            }
        }

        void Control(byte type, Reader r)
        {
            switch (type)
            {
                case Msg.MouseMove: { int x = r.I32(); input.Move(x, r.I32()); break; }
                case Msg.MouseButton: { int b = r.U8(); bool down = r.Bool(); int x = r.I32(); input.Button(b, down, x, r.I32()); break; }
                case Msg.Wheel: { int v = r.I32(); input.Wheel(v, r.I32()); break; }
                case Msg.Key: { int vk = r.U8(), scan = r.U16(), flags = r.U8(); input.Key(vk, scan, flags, r.U8()); break; }
                case Msg.Text: foreach (char c in r.Str(256)) input.Char(c); break;
                case Msg.ReleaseKeys: input.ReleaseAll(); break;
                case Msg.Command: Run((HostCommand)r.U8()); break;
            }
        }

        void Run(HostCommand c)
        {
            switch (c)
            {
                case HostCommand.CtrlAltDel: SecureAttention.Ask(server.Service); break;
                case HostCommand.Lock: Win32.LockWorkStation(); break;
                case HostCommand.TaskManager:
                    foreach (int up in new[] { 0, Win32.KEY_UP })
                        foreach (int vk in up == 0 ? new[] { 0xA2, 0xA0, 0x1B } : new[] { 0x1B, 0xA0, 0xA2 })
                            input.Key(vk, vk == 0xA2 ? 0x1D : vk == 0xA0 ? 0x2A : 0x01, up, LockState());
                    break;
            }
        }

        static int LockState() { return (Win32.GetKeyState(0x14) & 1) | (Win32.GetKeyState(0x90) & 1) << 1 | (Win32.GetKeyState(0x91) & 1) << 2; }

        void Pong(Reader r)
        {
            double t = r.F64();
            viewerRtt = r.F64();
            LinkMeter l = link; FileService f = files;
            if (l != null) l.Observe(viewerRtt);
            // Quien ve la pantalla ya mantiene despierto el equipo; quien solo tiene abiertos los archivos, mientras copia algo.
            if (FilesOnly && f != null && f.Busy) Win32.SetThreadExecutionState(1);
            var p = Packet.Create(Msg.Pong, 32);
            p.F64(t).F64(Clock.Ms);
            channel.Send(Lane.Control, p);
        }

        static string Clean(string s)
        {
            var sb = new StringBuilder();
            // Fuera tambien los caracteres invisibles, que podrian disfrazar el nombre en el aviso.
            foreach (char c in s) if (!char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format && sb.Length < 64) sb.Append(c);
            return sb.Length == 0 ? "Otro equipo" : sb.ToString();
        }

        // ------------------------------------------------------------ apertura

        // Solo quiere archivos y en este equipo estan desactivados: no hay nada que ofrecerle.
        bool Useless()
        {
            if (!FilesOnly || (server.Settings.Permissions & Allow.Files) != 0) return false;
            End(ByeReason.NoFiles);
            return true;
        }

        void Begin(bool hevc)
        {
            if (Useless()) return;
            if (!server.Settings.AskFirst) { OpenSession(hevc); return; }
            var p = Packet.Create(Msg.Status);
            p.U8((int)HostStatus.AwaitingApproval).Str("");
            channel.Send(Lane.Control, p);
            Util.Start("Permiso", ThreadPriority.Normal, delegate
            {
                Func<HostSession, bool> ask = server.Approver;
                bool ok = ask != null && ask(this);
                if (ok) OpenSession(hevc); else End(ByeReason.Rejected);
            });
        }

        void OpenSession(bool hevc)
        {
            if (Useless()) return;
            lock (gate)
            {
                if (ended) return;
                if (!FilesOnly)
                {
                    input = new InputInjector();
                    screen = new ScreenSender(channel, options, hevc, server.Service);
                    screen.ScreenChanged += input.SetScreen;
                }
                link = screen != null ? screen.Link : new LinkMeter();
                link.Observe(viewerRtt);
                files = new FileService(channel, link, server.Service);
                open = true;
                Welcome(); // con todo listo: el visor empieza a pedir en cuanto lo recibe
                if (screen != null) screen.Start();
                Apply(options);
            }
            server.Activate(this);
        }

        void Welcome() { var w = Packet.Create(Msg.Welcome); server.Describe().Write(w); channel.Send(Lane.Control, w); }

        /// <summary>Han cambiado los permisos en este equipo: se aplican ya y el visor se entera.</summary>
        public void SettingsChanged()
        {
            lock (gate)
            {
                if (!open || ended || Useless()) return;
                Welcome();
                if (input != null && (server.Settings.Permissions & Allow.Control) == 0) input.ReleaseAll();
                if ((server.Settings.Permissions & Allow.Files) == 0) files.Stop();
            }
            Apply(options);
        }

        void Apply(ViewOptions o)
        {
            lock (gate)
            {
                options = o;
                if (!open || ended || FilesOnly) return;
                Allow allowed = server.Settings.Permissions;
                screen.Update(o);
                bool wantAudio = o.Audio && (allowed & Allow.Audio) != 0;
                if (wantAudio && audio == null) { audio = new AudioSender(channel, screen.Link); }
                else if (!wantAudio && audio != null) { audio.Dispose(); audio = null; }
                bool wantClip = o.Clipboard && (allowed & Allow.Clipboard) != 0;
                if (wantClip && clipboard == null) clipboard = new ClipboardSync(channel, false);
                else if (!wantClip && clipboard != null) { clipboard.Dispose(); clipboard = null; }
            }
        }

        // ------------------------------------------------------------ cierre

        /// <summary>Termina la sesion avisando al visor del motivo.</summary>
        public void End(ByeReason reason)
        {
            var p = Packet.Create(Msg.Bye);
            p.U8((int)reason).Str("");
            channel.Send(Lane.Control, p);
            Util.Start("Despedida", ThreadPriority.Normal, delegate { channel.Flush(500); Thread.Sleep(50); channel.Close(); });
        }

        void OnClosed(string why)
        {
            Util.Start("Cierre", ThreadPriority.Normal, delegate
            {
                lock (gate)
                {
                    if (ended) return;
                    ended = true;
                    watchdog.Dispose();
                    if (input != null) input.Dispose(); // suelta teclas y botones lo primero
                    if (screen != null) screen.Dispose();
                    if (audio != null) audio.Dispose();
                    if (clipboard != null) clipboard.Dispose();
                    if (files != null) files.Dispose();
                    channel.Dispose();
                }
                Log.Info("Sesión de " + ViewerName + " terminada" + (why == null ? "" : ": " + why));
                server.Ended(this);
            });
        }
    }
}
