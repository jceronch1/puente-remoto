// Tailscale une los equipos de un usuario por Internet en una red privada. Puede ser el que tenga instalado en Windows, que se
// usa sin tocar nada, o el que lleva Puente dentro (TailscaleNode.cs). En los dos casos hay que saber que equipos hay, porque
// en esa red no existe la difusion: para encontrar un numero hay que preguntar a cada uno.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Puente.Net
{
    public enum TailscaleState { Missing, Stopped, NeedsLogin, Running, Starting }

    /// <summary>Como esta Tailscale en este equipo y que otros con Windows hay encendidos en su red.</summary>
    public sealed class Tailnet
    {
        public TailscaleState State;
        /// <summary>Es el que lleva Puente dentro, no uno instalado en Windows.</summary>
        public bool Built;
        /// <summary>Falta que quien administra la cuenta apruebe este equipo.</summary>
        public bool Approval;
        /// <summary>Direccion de este equipo en esa red.</summary>
        public string Own = "";
        public readonly List<IPAddress> Peers = new List<IPAddress>();
        /// <summary>Sus nombres, en el mismo orden.</summary>
        public readonly List<string> Names = new List<string>();
    }

    public static class Tailscale
    {
        public const string Download = "https://tailscale.com/download/windows";
        const int WaitMs = 3000, FreshMs = 3000, MaxPeers = 100;

        static readonly object gate = new object();
        static volatile Tailnet last = new Tailnet();
        static double readAt = double.MinValue;
        static bool warned;

        /// <summary>Solo para pruebas: lo que contestaria el programa, "" si no contesta o null si no esta instalado.</summary>
        public static Func<string> TestStatus;

        /// <summary>Lo ultimo que se sabe, sin esperar.</summary>
        public static Tailnet Last { get { return last; } }

        static volatile Tailnet built; static volatile TailscaleGate gateway;
        /// <summary>
        /// Como esta el que lleva Puente dentro y por donde se sale por el; null si no se usa. Lo dice quien lo tiene en marcha:
        /// este programa o el servicio.
        /// </summary>
        public static void Use(Tailnet net, int port, string secret)
        {
            if (net == null || port == 0) gateway = null; else if (gateway == null || !gateway.Same(port, secret)) gateway = new TailscaleGate(port, secret);
            built = net;
            if (net != null ? last.State != TailscaleState.Running || last.Built : last.Built) last = net ?? installed;
        }
        /// <summary>El instalado en Windows, y no el de Puente, une a este equipo con los demas del usuario.</summary>
        public static bool Installed { get { return last.State == TailscaleState.Running && !last.Built; } }
        /// <summary>El de Puente, si hay que salir por el; null si se llega por la red de Windows.</summary>
        public static TailscaleGate Gateway(IPAddress a) { Tailnet b = built; return b != null && b.State == TailscaleState.Running && last.Built && InRange(a) ? gateway : null; }
        /// <summary>Solo para pruebas: como recien abierto.</summary>
        internal static void Forget() { lock (gate) { last = new Tailnet(); readAt = double.MinValue; } }

        /// <summary>Lo pregunta, salvo que lo sepa desde hace muy poco. Puede tardar: no llamarlo desde el hilo de la ventana.</summary>
        public static Tailnet Read()
        {
            lock (gate)
            {
                Tailnet own = built;
                if (TestStatus != null) return last = Parse(TestStatus());
                if (Host.HostServer.LoopbackOnly) return last = own ?? new Tailnet(); // las pruebas no miran la red de verdad
                if (last.Built || Clock.Ms - readAt >= FreshMs)
                {
                    string exe = Exe();
                    installed = Parse(exe == null ? null : Ask(exe));
                    readAt = Clock.Ms;
                }
                // Si el instalado funciona, se usa ese: ya esta en la red de Windows.
                return last = installed.State != TailscaleState.Running && own != null ? own : installed;
            }
        }
        static Tailnet installed = new Tailnet();

        /// <summary>Direcciones que reparte Tailscale: 100.64.0.0/10 y fd7a:115c:a1e0::/48.</summary>
        public static bool InRange(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            byte[] b = a.GetAddressBytes();
            if (b.Length == 4) return b[0] == 100 && b[1] >= 64 && b[1] < 128;
            return b[0] == 0xFD && b[1] == 0x7A && b[2] == 0x11 && b[3] == 0x5C && b[4] == 0xA1 && b[5] == 0xE0;
        }

        /// <summary>A esa direccion se llega por Tailscale. Otras redes privadas usan el mismo intervalo: sin el instalado, no.</summary>
        public static bool Owns(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            return last.Peers.Contains(a) || Gateway(a) != null || (InRange(a) && !Host.HostServer.LoopbackOnly && Exe() != null);
        }

        static string Exe()
        {
            string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Tailscale\tailscale.exe");
            if (File.Exists(usual)) return usual;
            // Instalado en otra carpeta: la misma que su servicio.
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tailscale"))
            {
                string image = k == null ? null : k.GetValue("ImagePath") as string;
                if (image == null) return null;
                int end = image.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                try
                {
                    string other = end < 0 ? null : Path.Combine(Path.GetDirectoryName(image.Substring(0, end).TrimStart('"')) ?? "", "tailscale.exe");
                    return other != null && Path.IsPathRooted(other) && File.Exists(other) ? other : null;
                }
                catch (ArgumentException) { return null; }
            }
        }

        // Contesta con un JSON aunque este apagado o sin iniciar sesion; si su servicio no esta en marcha, con nada.
        static string Ask(string exe)
        {
            var i = new ProcessStartInfo(exe, "status --json"); i.UseShellExecute = false; i.CreateNoWindow = true; i.RedirectStandardOutput = true; i.StandardOutputEncoding = Encoding.UTF8;
            try
            {
                using (Process p = Process.Start(i))
                {
                    Task<string> text = p.StandardOutput.ReadToEndAsync();
                    if (text.Wait(WaitMs)) return text.Result;
                    try { p.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                }
            }
            catch (Exception e)
            {
                if (!(e is System.ComponentModel.Win32Exception) && !(e is InvalidOperationException) && !(e is IOException) && !(e is AggregateException)) throw;
                if (!warned) Log.Warn("No se puede preguntar a Tailscale: " + e.Message);
                warned = true;
            }
            return "";
        }

        internal static Tailnet Parse(string json)
        {
            var t = new Tailnet();
            if (json == null) return t;
            t.State = TailscaleState.Stopped;
            Dictionary<string, object> all;
            var reader = new JavaScriptSerializer(); reader.MaxJsonLength = int.MaxValue;
            try { all = reader.DeserializeObject(json) as Dictionary<string, object>; }
            catch (ArgumentException) { return t; }
            catch (InvalidOperationException) { return t; }
            if (all != null) t = From(all);
            if (t.State == TailscaleState.Starting) t.State = TailscaleState.Stopped;
            return t;
        }

        /// <summary>Lo mismo, ya leido.</summary>
        internal static Tailnet From(Dictionary<string, object> all)
        {
            var t = new Tailnet(); t.State = TailscaleState.Stopped;
            string state = Value(all, "BackendState") as string;
            if (state == "NeedsLogin" || state == "NeedsMachineAuth") { t.State = TailscaleState.NeedsLogin; t.Approval = state == "NeedsMachineAuth"; }
            if (state == "Starting" || state == "NoState") t.State = TailscaleState.Starting;
            if (state != "Running") return t;
            t.State = TailscaleState.Running;
            IPAddress own = Address(Value(all, "Self") as Dictionary<string, object>);
            if (own != null) t.Own = own.ToString();
            var peers = Value(all, "Peer") as Dictionary<string, object>;
            if (peers == null) return t;
            foreach (object o in peers.Values)
            {
                var p = o as Dictionary<string, object>;
                IPAddress a = Address(p);
                if (a == null || Equals(Value(p, "Online"), false) || !string.Equals(Value(p, "OS") as string, "windows", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.Peers.Count == MaxPeers) break;
                t.Peers.Add(a); t.Names.Add(Value(p, "HostName") as string ?? "");
            }
            return t;
        }

        static object Value(Dictionary<string, object> d, string name) { object o; return d != null && d.TryGetValue(name, out o) ? o : null; }

        static IPAddress Address(Dictionary<string, object> computer)
        {
            var list = computer == null ? null : Value(computer, "TailscaleIPs") as object[];
            IPAddress a;
            if (list != null) foreach (object o in list) if (IPAddress.TryParse(o as string, out a) && a.AddressFamily == AddressFamily.InterNetwork) return a;
            return null;
        }
    }
}
