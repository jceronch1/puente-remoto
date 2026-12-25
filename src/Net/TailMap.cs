// Lo que cuenta el servidor de coordinacion de Tailscale: que equipos hay en la red del usuario, por donde se llega a cada uno,
// que tienen permitido y que servidores de reserva hay. Primero llega todo y despues, solo lo que cambia.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Puente.Net
{
    /// <summary>Un servidor de reserva: pasa los paquetes de los equipos que no consiguen verse, y dice a cada uno como se le ve.</summary>
    sealed class TailServer
    {
        public string Host = "", Cert = "", Four = "", Six = "", TestAddress = "";
        /// <summary>Puertos de TLS y de STUN; -1 si no tiene.</summary>
        public int Port, Stun;
        public bool Insecure, OnlyStun;
    }

    /// <summary>Los de una ciudad: da igual cual se use.</summary>
    sealed class TailRegion { public int Id; public string Name; public bool Avoid; public readonly List<TailServer> Servers = new List<TailServer>(); }

    /// <summary>Otro equipo de la red.</summary>
    sealed class TailPeer
    {
        public long Id; public byte[] Key, Disco; public IPAddress Own; public string Name = "", System = "";
        /// <summary>Region en la que esta conectado; 0 si no se sabe.</summary>
        public int Home;
        /// <summary>Jailed: no puede empezar conexiones con este equipo.</summary>
        public bool Online, Jailed;
        public readonly List<Ep> At = new List<Ep>();
    }

    /// <summary>Quien puede entrar en este equipo por UDP y a que puertos.</summary>
    sealed class TailRule
    {
        readonly List<uint> from = new List<uint>(); // parejas: primera y ultima
        readonly List<int> ports = new List<int>();

        public bool Allows(uint who, int port)
        {
            for (int i = 0; i < from.Count; i += 2)
                if (who >= from[i] && who <= from[i + 1]) for (int k = 0; k < ports.Count; k += 2) if (port >= ports[k] && port <= ports[k + 1]) return true;
            return false;
        }

        /// <summary>Null si no trata de este equipo.</summary>
        public static TailRule Read(Dictionary<string, object> d, uint own)
        {
            var r = new TailRule(); object[] kinds = TailBook.List(d, "IPProto");
            if (kinds.Length > 0 && !Array.Exists(kinds, k => k is int && (int)k == 17)) return null;
            foreach (object o in TailBook.List(d, "DstPorts"))
            {
                var p = o as Dictionary<string, object>; uint a, b; if (p == null || !Range(RelayWire.Text(p, "IP"), out a, out b) || own < a || own > b) continue;
                Dictionary<string, object> n = TailBook.Part(p, "Ports"); if (n != null) { r.ports.Add(RelayWire.Int(n, "First")); r.ports.Add(RelayWire.Int(n, "Last")); }
            }
            foreach (object o in TailBook.List(d, "SrcIPs")) { uint a, b; if (Range(o as string, out a, out b)) { r.from.Add(a); r.from.Add(b); } }
            return r.from.Count > 0 && r.ports.Count > 0 ? r : null;
        }

        // "*", una direccion, una red (a/n) o un intervalo (a-b). Las IPv6 no se usan aqui.
        static bool Range(string s, out uint a, out uint b)
        {
            a = 0; b = uint.MaxValue;
            if (s == "*") return true;
            if (string.IsNullOrEmpty(s)) return false;
            int cut = s.IndexOfAny(new[] { '/', '-' }), bits;
            if (cut < 0) { if (!Number(s, out a)) return false; b = a; return true; }
            if (!Number(s.Substring(0, cut), out a)) return false;
            if (s[cut] == '-') return Number(s.Substring(cut + 1), out b);
            if (!int.TryParse(s.Substring(cut + 1), out bits) || bits < 0 || bits > 32) return false;
            uint rest = bits == 0 ? uint.MaxValue : (1u << 32 - bits) - 1; a &= ~rest; b = a | rest;
            return true;
        }
        static bool Number(string s, out uint v) { IPAddress a; v = 0; if (!IPAddress.TryParse(s, out a) || a.AddressFamily != AddressFamily.InterNetwork) return false; v = Number(a); return true; }
        public static uint Number(IPAddress four) { byte[] b = four.GetAddressBytes(); return (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3]; }
    }

    /// <summary>La red tal como esta en un momento. No cambia: cada novedad da otra.</summary>
    sealed class TailMap
    {
        public IPAddress Own;
        public bool Approved, Expired;
        /// <summary>La cuenta exige que cada equipo lleve la firma de otro (Tailnet Lock).</summary>
        public bool Locked;
        /// <summary>Cuando hay que volver a iniciar sesion; MaxValue si nunca.</summary>
        public DateTime Until = DateTime.MaxValue;
        public readonly List<TailPeer> Peers = new List<TailPeer>();
        public readonly Dictionary<int, TailRegion> Regions = new Dictionary<int, TailRegion>();
        public readonly List<TailRule> Rules = new List<TailRule>();
    }

    /// <summary>Lo recibido hasta ahora.</summary>
    sealed class TailBook
    {
        readonly SortedDictionary<long, Dictionary<string, object>> peers = new SortedDictionary<long, Dictionary<string, object>>();
        readonly SortedDictionary<string, object[]> filters = new SortedDictionary<string, object[]>(StringComparer.Ordinal);
        Dictionary<string, object> self, regions = new Dictionary<string, object>(); bool locked;

        // ------------------------------------------------------------ JSON

        static readonly object[] none = new object[0];
        public static object Value(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
        public static Dictionary<string, object> Part(Dictionary<string, object> d, string k) { return Value(d, k) as Dictionary<string, object>; }
        public static object[] List(Dictionary<string, object> d, string k) { return Value(d, k) as object[] ?? none; }
        public static long Whole(object v) { return v is int ? (int)v : v is long ? (long)v : v is decimal && Math.Abs((decimal)v) < long.MaxValue ? (long)(decimal)v : 0; }

        /// <summary>Las claves van como "tipo:hexadecimal". Null si no es valida o son todo ceros, que es no tenerla.</summary>
        public static byte[] Key(string text, string kind)
        {
            if (text == null || text.Length != kind.Length + 65 || text[kind.Length] != ':' || !text.StartsWith(kind, StringComparison.Ordinal)) return null;
            var b = new byte[32]; int any = 0;
            for (int i = 0; i < 32; i++) { byte v; if (!byte.TryParse(text.Substring(kind.Length + 1 + i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v)) return null; b[i] = v; any |= v; }
            return any == 0 ? null : b;
        }
        public static string Key(string kind, byte[] key) { return kind + ":" + Hex(key); }
        public static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }

        static DateTime? Date(object v)
        {
            DateTime t;
            if (!DateTime.TryParse(v as string, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t) || t.Year < 1971) return null;
            return t;
        }

        // ------------------------------------------------------------ novedades

        public TailMap Apply(Dictionary<string, object> m)
        {
            self = Part(m, "Node") ?? self;
            if (self == null) throw new InvalidDataException("Tailscale no ha dicho quién es este equipo");
            Dictionary<string, object> derp = Part(Part(m, "DERPMap"), "Regions");
            if (derp != null) regions = derp;

            object[] all = List(m, "Peers");
            if (all.Length > 0) { peers.Clear(); Put(all); }
            foreach (object id in List(m, "PeersRemoved")) peers.Remove(Whole(id));
            Put(List(m, "PeersChanged"));
            Dictionary<string, object> online = Part(m, "OnlineChange"), p;
            if (online != null) foreach (KeyValuePair<string, object> o in online) { long id; if (long.TryParse(o.Key, out id) && peers.TryGetValue(id, out p)) p["Online"] = o.Value; }
            foreach (object o in List(m, "PeersChangedPatch"))
            {
                var c = o as Dictionary<string, object>; if (c == null || !peers.TryGetValue(Whole(Value(c, "NodeID")), out p)) continue;
                if (Whole(Value(c, "DERPRegion")) != 0) p["HomeDERP"] = c["DERPRegion"];
                foreach (string k in new[] { "Endpoints", "Key", "DiscoKey", "Online", "KeyExpiry" }) if (Value(c, k) != null) p[k] = c[k];
            }

            if (Value(m, "PacketFilter") != null) filters["base"] = List(m, "PacketFilter");
            Dictionary<string, object> named = Part(m, "PacketFilters");
            if (named != null)
            {
                if (named.ContainsKey("*") && named["*"] == null) filters.Clear();
                foreach (KeyValuePair<string, object> f in named) if (f.Key != "*") { if (f.Value == null) filters.Remove(f.Key); else filters[f.Key] = List(named, f.Key); }
            }
            Dictionary<string, object> signed = Part(m, "TKAInfo");
            if (signed != null) locked = !RelayWire.Flag(signed, "Disabled");
            return Now();
        }

        void Put(object[] all) { foreach (object o in all) { var d = o as Dictionary<string, object>; if (d != null) peers[Whole(Value(d, "ID"))] = d; } }

        static IPAddress Four(Dictionary<string, object> node)
        {
            foreach (object o in List(node, "Addresses")) { IPAddress a; string s = o as string; if (s != null && s.EndsWith("/32", StringComparison.Ordinal) && IPAddress.TryParse(s.Substring(0, s.Length - 3), out a) && a.AddressFamily == AddressFamily.InterNetwork) return a; }
            return null;
        }

        TailMap Now()
        {
            var t = new TailMap(); t.Own = Four(self); t.Approved = RelayWire.Flag(self, "MachineAuthorized"); t.Expired = RelayWire.Flag(self, "Expired"); t.Locked = locked;
            t.Until = Date(Value(self, "KeyExpiry")) ?? DateTime.MaxValue;
            foreach (Dictionary<string, object> d in peers.Values)
            {
                // Los que no aceptarian conexiones de este equipo, o se ven con otra direccion que la suya, no sirven aqui.
                if (RelayWire.Flag(d, "UnsignedPeerAPIOnly") || RelayWire.Flag(d, "IsWireGuardOnly") || RelayWire.Flag(d, "Expired") || RelayWire.Text(d, "SelfNodeV4MasqAddrForThisPeer") != "") continue;
                var p = new TailPeer(); Dictionary<string, object> host = Part(d, "Hostinfo");
                p.Id = Whole(Value(d, "ID")); p.Key = Key(RelayWire.Text(d, "Key"), "nodekey"); p.Disco = Key(RelayWire.Text(d, "DiscoKey"), "discokey"); p.Own = Four(d);
                if (p.Key == null || p.Own == null) continue;
                p.Online = RelayWire.Flag(d, "Online"); p.Jailed = RelayWire.Flag(d, "IsJailed"); p.Home = RelayWire.Int(d, "HomeDERP");
                string old = RelayWire.Text(d, "DERP"); // "127.3.3.40:region", como se decia antes
                if (p.Home == 0 && old.StartsWith("127.3.3.40:", StringComparison.Ordinal)) int.TryParse(old.Substring(11), out p.Home);
                if (host != null) { p.Name = RelayWire.Text(host, "Hostname"); p.System = RelayWire.Text(host, "OS"); }
                foreach (object o in List(d, "Endpoints")) { Ep e; if (Place(o as string, out e)) p.At.Add(e); }
                t.Peers.Add(p);
            }
            foreach (object o in regions.Values)
            {
                var d = o as Dictionary<string, object>; if (d == null) continue;
                var r = new TailRegion(); r.Id = RelayWire.Int(d, "RegionID"); r.Name = RelayWire.Text(d, "RegionName"); r.Avoid = RelayWire.Flag(d, "Avoid") || RelayWire.Flag(d, "NoMeasureNoHome");
                foreach (object n in List(d, "Nodes"))
                {
                    var e = n as Dictionary<string, object>; if (e == null) continue;
                    var s = new TailServer(); s.Host = RelayWire.Text(e, "HostName"); s.Cert = RelayWire.Text(e, "CertName"); s.Four = RelayWire.Text(e, "IPv4"); s.Six = RelayWire.Text(e, "IPv6"); s.TestAddress = RelayWire.Text(e, "STUNTestIP");
                    s.Port = RelayWire.Int(e, "DERPPort"); if (s.Port == 0) s.Port = 443;
                    s.Stun = RelayWire.Int(e, "STUNPort"); if (s.Stun == 0) s.Stun = 3478;
                    s.Insecure = RelayWire.Flag(e, "InsecureForTests"); s.OnlyStun = RelayWire.Flag(e, "STUNOnly");
                    r.Servers.Add(s);
                }
                if (r.Id > 0 && r.Servers.Count > 0) t.Regions[r.Id] = r;
            }
            if (t.Own != null) foreach (object[] f in filters.Values) foreach (object o in f) { var d = o as Dictionary<string, object>; TailRule r = d == null ? null : TailRule.Read(d, TailRule.Number(t.Own)); if (r != null) t.Rules.Add(r); }
            return t;
        }

        /// <summary>"1.2.3.4:5" o "[::1]:5".</summary>
        public static bool Place(string s, out Ep e)
        {
            e = new Ep(); int cut = s == null ? -1 : s.LastIndexOf(':'), port; IPAddress a;
            if (cut < 1 || !int.TryParse(s.Substring(cut + 1), out port) || port < 1 || port > 65535 || !IPAddress.TryParse(s.Substring(0, cut).Trim('[', ']'), out a)) return false;
            e = new Ep(a, port); return true;
        }
    }
}
