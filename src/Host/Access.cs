// Estado del acceso a este equipo. La interfaz lo ve igual tanto si lo atiende este programa como si lo hace el servicio.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Puente.Host
{
    public sealed class AccessState
    {
        public bool Enabled, RelayEnabled, RelayOnline, RouterEnabled, HasPermanent;
        public int Port;
        public string Password = "", Id = "", Error = "", RelayError = "", PublicAddress = "", RouterError = "";
        // Servidor con el que buscar a otros por su numero, para quien conecta desde este equipo
        public string Meeting = "", MeetingKey = "";
        // El servidor, si lo es este equipo, y el codigo con que lo usan los demas
        public bool ServerEnabled, ServerOn;
        public int ServerPort;
        public string ServerError = "", ServerAddress = "", ServerRouterError = "", Invitation = "";
        // Por Internet sin servidor: si se deja encontrar por su numero en la red publica, y si su router lo pone dificil
        public bool InternetEnabled, InternetReady, InternetFailed, InternetHard;
        // El Tailscale que lleva Puente dentro, y por donde se sale por el
        public bool TailEnabled, TailApproval;
        public Net.TailscaleState TailState;
        public string TailOwn = "", TailLogin = "", TailError = "", TailSecret = "";
        public int TailGate;
        public List<string> TailPeers = new List<string>(), TailNames = new List<string>();
        // Quien esta conectado. Si son varios, los datos son los de quien ve la pantalla o, si no la ve nadie, los del primero.
        public bool InSession, Relayed, FilesOnly;
        public string Viewer = "", Address = "";
        /// <summary>Cuantos equipos mas, ademas de ese.</summary>
        public int More;

        /// <summary>"X está conectado", "X y 2 más están conectados".</summary>
        public string Who(string one = "está conectado", string many = "están conectados") { return Names() + " " + (More > 0 ? many : one); }
        public string Names() { return Viewer + (More > 0 ? " y " + More + " más" : ""); }

        public static AccessState Of(HostServer s)
        {
            var a = new AccessState();
            a.Enabled = s.Settings.AccessEnabled; a.Port = s.Port; a.Password = s.TemporaryPassword; a.Error = s.Error ?? "";
            a.HasPermanent = s.Settings.PermanentVerifier != "";
            a.Id = s.Settings.DeviceId;
            Server(s, a);
            Net.InternetHost i = s.Internet;
            if (i != null) { a.InternetEnabled = true; a.InternetReady = i.State == Net.InternetHost.Phase.Ready; a.InternetFailed = i.State == Net.InternetHost.Phase.Failed; a.InternetHard = i.Hard; }
            Net.TailscaleNode t = s.Tail;
            if (t != null)
            {
                Net.Tailnet n = t.Net;
                a.TailEnabled = true; a.TailState = n.State; a.TailApproval = n.Approval; a.TailOwn = n.Own; a.TailLogin = t.LoginUrl; a.TailError = t.Error; a.TailGate = t.Gate; a.TailSecret = t.Secret;
                a.TailPeers = n.Peers.ConvertAll(p => p.ToString()); a.TailNames = n.Names;
            }
            Net.RouterPort r = s.Router;
            if (r != null) { a.RouterEnabled = true; a.PublicAddress = r.Address; a.RouterError = r.Error; }
            List<HostSession> all = s.Sessions;
            if (all.Count > 0)
            {
                HostSession h = all[0];
                a.InSession = true; a.Viewer = h.ViewerName; a.Address = h.Address; a.Relayed = h.Relayed; a.FilesOnly = h.FilesOnly;
                a.More = all.Select(x => x.ViewerName).Distinct().Count() - 1;
            }
            return a;
        }

        /// <summary>Para salir por el Tailscale que tiene en marcha quien atiende este equipo.</summary>
        internal void UseTailscale()
        {
            if (!TailEnabled) { Net.Tailscale.Use(null, 0, ""); return; }
            var n = new Net.Tailnet(); n.Built = true; n.State = TailState; n.Approval = TailApproval; n.Own = TailOwn;
            foreach (string p in TailPeers) n.Peers.Add(System.Net.IPAddress.Parse(p));
            n.Names.AddRange(TailNames);
            Net.Tailscale.Use(n, TailGate, TailSecret);
        }

        static void Server(HostServer s, AccessState a)
        {
            Net.RelayHost r = s.Relay; Net.RouterPort p = s.HubRouter;
            a.Meeting = s.Meeting(out a.MeetingKey);
            if (r != null) { a.RelayEnabled = true; a.RelayOnline = r.Online; a.RelayError = r.Error ?? ""; }
            if (!s.Settings.ServerEnabled) return;
            a.ServerEnabled = true; a.ServerOn = s.Hub != null; a.ServerPort = s.Settings.ServerPort; a.ServerError = s.HubError; a.Invitation = s.Invitation();
            if (p != null) { a.ServerAddress = p.Address; a.ServerRouterError = p.Error; }
        }
    }

    public interface IAccess : IDisposable
    {
        AccessState State { get; }
        /// <summary>Lo atiende el servicio de Windows, no este programa.</summary>
        bool Service { get; }
        /// <summary>Puede llegar desde cualquier hilo.</summary>
        event Action Changed;
        void Renew();
        void Disconnect();
        /// <summary>Pide una pagina para iniciar sesion en Tailscale: aparecera en el estado.</summary>
        void TailLogin();
    }

    public sealed class LocalAccess : IAccess
    {
        readonly HostServer server;
        public LocalAccess(HostServer s) { server = s; s.Changed += delegate { Action h = Changed; if (h != null) h(); }; }
        public AccessState State { get { return AccessState.Of(server); } }
        public bool Service { get { return false; } }
        public event Action Changed;
        public void Renew() { Util.Start("Contraseña nueva", System.Threading.ThreadPriority.Normal, server.Renew); }
        public void Disconnect() { server.Disconnect(); }
        public void TailLogin() { Net.TailscaleNode t = server.Tail; if (t != null) t.Login(); }
        public void Dispose() { server.Dispose(); }
    }
}
