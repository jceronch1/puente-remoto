// Servidor propio (rele): donde se encuentran los equipos por su numero cuando no estan en la misma red, sin abrir
// puertos en ninguno de los dos.
//
// Los dos extremos llaman al rele, y este une las dos conexiones. No puede ver ni alterar nada: por el solo pasa el
// canal cifrado de extremo a extremo. Cada equipo propone su numero de 9 cifras, que queda ligado a su clave ECDSA: nadie
// mas puede usarlo. Si ya era de otro, el rele le da uno distinto.
//
// Dialogo: lineas JSON hasta que se unen las conexiones; despues, bytes tal cual.
//   rele   -> todos  {"puente":1,"nonce":"...","key":true|false}
//   equipo -> rele   {"op":"host","id":"123456789","pub":"..","sig":"..","mac":"..","port":21900,"tag":"..","ips":[..]}   <- {"ok":true,"id":"123456789"}
//   rele   -> equipo {"op":"call","token":"..","ip":".."}      (y {"op":"ping"} cada 25 s)
//   equipo -> rele   {"op":"accept","token":".."}              <- {"ok":true} y empieza el tunel
//   visor  -> rele   {"op":"call","id":"123456789","mac":".."} <- {"ok":true,"ips":[..],"port":..,"tag":".."} y luego {"go":true}
//   cualquiera -> rele {"op":"test","mac":".."}                <- {"ok":true} si la clave es correcta
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Puente.App;
using Puente.Host;

namespace Puente.Net
{
    /// <summary>Error que el rele explica con palabras.</summary>
    public sealed class RelayException : Exception
    {
        public readonly Advice Advice;
        public RelayException(string m, Advice a = Advice.None) : base(m) { Advice = a; }
    }

    /// <summary>El otro esta y contesta, pero con el no se puede conectar: explica mas que cualquier otra cosa que falle.</summary>
    public sealed class OldVersionException : Exception { public OldVersionException() : base("Ese equipo contesta por Tailscale, pero no deja conectar. Seguramente tiene una versión anterior de Puente: pon la misma en los dos.") { } }

    /// <summary>Que puede hacer el usuario para llegar a un equipo que no aparece por su numero.</summary>
    public enum Advice { None, Internet, Tailscale }

    /// <summary>Direccion y clave de un servidor en una sola linea, para llevarlas a otro equipo: puente://direccion/clave.</summary>
    public sealed class ServerCode
    {
        public const string Prefix = "puente://";
        public readonly string Address, Key;

        public ServerCode(string address, string key)
        {
            string usual = ":" + RelayWire.DefaultPort;
            Address = address.EndsWith(usual) && (address[0] == '[' || address.IndexOf(':') == address.Length - usual.Length) ? address.Substring(0, address.Length - usual.Length) : address;
            Key = key;
        }

        /// <summary>null si el texto no es un codigo.</summary>
        public static ServerCode Parse(string text)
        {
            text = (text ?? "").Trim();
            if (text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) text = text.Substring(Prefix.Length);
            int cut = text.IndexOf('/');
            if (cut <= 0 || text.Length > 600) return null;
            string address = text.Substring(0, cut);
            try { if (Target.Parse(address, RelayWire.DefaultPort).Id != null) return null; } catch (FormatException) { return null; }
            return new ServerCode(address, Uri.UnescapeDataString(text.Substring(cut + 1)));
        }

        public override string ToString() { return Prefix + Address + "/" + Uri.EscapeDataString(Key); }

        /// <summary>Clave nueva, imposible de adivinar y sin letras que se confundan.</summary>
        public static string NewKey() { return Crypto.Readable(24); }
    }

    static class RelayWire
    {
        public const int DefaultPort = 21910;
        const int MaxLine = 8192;

        public static void Send(Socket s, params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2) if (pairs[i + 1] != null) d[(string)pairs[i]] = pairs[i + 1];
            byte[] b = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(d) + "\n");
            Handshake.SendAll(s, b, b.Length);
        }

        /// <summary>Lee una linea sin tocar lo que venga detras, que ya puede ser del tunel.</summary>
        public static Dictionary<string, object> Receive(Socket s)
        {
            var line = new MemoryStream();
            var b = new byte[1];
            while (true)
            {
                if (s.Receive(b, 0, 1, SocketFlags.None) <= 0) throw new EndOfStreamException("El servidor ha cerrado la conexión");
                if (b[0] == '\n') break;
                line.WriteByte(b[0]);
                if (line.Length > MaxLine) throw new InvalidDataException("Respuesta del servidor no válida");
            }
            try
            {
                var d = new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(line.ToArray())) as Dictionary<string, object>;
                if (d == null) throw new InvalidDataException("Respuesta del servidor no válida");
                return d;
            }
            catch (ArgumentException) { throw new InvalidDataException("Respuesta del servidor no válida"); }
            catch (InvalidOperationException) { throw new InvalidDataException("Respuesta del servidor no válida"); }
        }

        public static string Text(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) ? v as string ?? "" : ""; }
        public static bool Flag(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v is bool && (bool)v; }
        public static int Int(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v is int ? (int)v : 0; }
        public static byte[] Bytes(Dictionary<string, object> d, string k)
        {
            try { return Convert.FromBase64String(Text(d, k)); } catch (FormatException) { return new byte[0]; }
        }
        public static List<string> Texts(Dictionary<string, object> d, string k)
        {
            var l = new List<string>(); object v;
            if (d.TryGetValue(k, out v) && v is object[]) foreach (object o in (object[])v) if (o is string && l.Count < 8) l.Add((string)o);
            return l;
        }

        public static string Mac(string key, byte[] nonce) { return Convert.ToBase64String(Crypto.Hmac(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes("puente-rele"), nonce)); }
        public static byte[] Signed(byte[] nonce, byte[] pub) { return Crypto.Sha256(Encoding.ASCII.GetBytes("puente-rele host"), nonce, pub); }

        static string Explain(string code)
        {
            switch (code)
            {
                case "clave": return "La clave del servidor no es correcta.";
                case "desconectado": return "Ese equipo no está en esta red ni conectado a tu servidor. Comprueba el número y que Puente esté abierto en él.";
                case "espera": return "Tu servidor pide esperar un momento por demasiados intentos.";
                case "firma": return "Tu servidor no reconoce la identidad de este equipo.";
                default: return "Tu servidor ha rechazado la conexión (" + code + ").";
            }
        }
        public static void Check(Dictionary<string, object> d) { string e = Text(d, "error"); if (e != "") throw new RelayException(Explain(e)); }

        /// <summary>
        /// Conecta con el rele y lee su saludo. Con una direccion de Internet, lo busca a la vez en esta red, por si esta
        /// dentro: muchos routers no dejan llegar desde casa a su propia direccion publica.
        /// </summary>
        public static Socket Open(string address, string key, int timeoutMs, Func<bool> cancelled, out byte[] nonce, out bool needsKey)
        {
            Target t = Target.Parse(address, DefaultPort);
            Func<Func<bool>, Socket> straight = stop => Dialer.Connect(Dialer.Resolve(t.Host, t.Port), timeoutMs, stop);
            IPAddress ip;
            if (string.IsNullOrEmpty(key) || (IPAddress.TryParse(t.Host, out ip) && Discovery.IsPrivate(ip))) return Greet(straight(cancelled), out nonce, out needsKey);
            return Greet(Dialer.Race(cancelled, straight, delegate(Func<bool> stop)
            {
                IPEndPoint near = Discovery.FindServer(key, t.Port);
                return near == null ? null : Dialer.Connect(new[] { near }, 3000, stop);
            }), out nonce, out needsKey);
        }

        public static Socket Greet(Socket s, out byte[] nonce, out bool needsKey)
        {
            try
            {
                s.ReceiveTimeout = 10000; s.SendTimeout = 10000; s.NoDelay = true;
                Dictionary<string, object> hello = Receive(s);
                if (Int(hello, "puente") != 1) throw new RelayException("Lo que contesta en esa dirección no es un servidor de Puente compatible.");
                nonce = Bytes(hello, "nonce"); needsKey = Flag(hello, "key");
                return s;
            }
            catch { s.Close(); throw; }
        }

        /// <summary>Comprueba la direccion y la clave de un rele. Devuelve null si todo esta bien, o el motivo.</summary>
        public static string Test(string address, string key)
        {
            try
            {
                byte[] nonce; bool needsKey;
                using (Socket s = Open(address, key, 8000, null, out nonce, out needsKey))
                {
                    if (needsKey && key == "") return "Ese servidor exige una clave.";
                    Send(s, "op", "test", "mac", needsKey ? Mac(key, nonce) : null);
                    Check(Receive(s));
                    return null;
                }
            }
            catch (SocketException e) { return Describe(e); }
            catch (IOException) { return "Lo que contesta en esa dirección no es un servidor de Puente."; }
            catch (InvalidDataException) { return "Lo que contesta en esa dirección no es un servidor de Puente."; }
            catch (RelayException e) { return e.Message; }
            catch (FormatException e) { return e.Message; }
        }

        public static string Describe(SocketException e)
        {
            switch (e.SocketErrorCode)
            {
                case SocketError.ConnectionRefused: return "Tu servidor no está en marcha o usa otro puerto.";
                case SocketError.TimedOut: return "Tu servidor no responde: puede estar apagado, o tener cerrado el puerto en su router o en su cortafuegos.";
                case SocketError.HostNotFound: case SocketError.NoData: case SocketError.TryAgain: return "No se encuentra la dirección de tu servidor.";
                case SocketError.NetworkUnreachable: case SocketError.HostUnreachable: return "No hay camino de red hasta tu servidor.";
                default: return NetText.Describe(e);
            }
        }

        public static void KeepAlive(Socket s)
        {
            var v = new byte[12];
            BitConverter.GetBytes(1).CopyTo(v, 0); BitConverter.GetBytes(20000).CopyTo(v, 4); BitConverter.GetBytes(3000).CopyTo(v, 8);
            try { s.IOControl(IOControlCode.KeepAliveValues, v, null); } catch (SocketException) { }
        }
    }

    // ---------------------------------------------------------------- equipo controlado

    /// <summary>Mantiene este equipo disponible en el rele y recoge las llamadas que llegan.</summary>
    public sealed class RelayHost : IDisposable
    {
        readonly HostServer server;
        readonly Settings settings;
        readonly string address, key;
        readonly int port;
        volatile bool stopping;
        Socket control;

        public bool Online { get; private set; }
        public string Error { get; private set; }

        public RelayHost(HostServer server, string address, string key)
        {
            this.server = server; settings = server.Settings;
            this.address = address; this.key = key; port = server.Port;
            Error = "";
            Util.Start("Servidor", ThreadPriority.Normal, Run);
        }

        /// <summary>Sigue valiendo para estos datos: no hace falta volver a conectar.</summary>
        public bool Fits(string address, string key, int port) { return this.address == address && this.key == key && this.port == port; }

        void Run()
        {
            int wait = 2000;
            while (!stopping)
            {
                try { Serve(ref wait); }
                catch (Exception e)
                {
                    if (stopping) return;
                    string text = e is SocketException ? RelayWire.Describe((SocketException)e) : e.Message;
                    if (text != Error) Log.Warn("Servidor: " + text);
                    Error = text;
                    if (!(e is SocketException) && !(e is IOException) && !(e is RelayException) && !(e is InvalidDataException)) Log.Error("Servidor", e);
                }
                if (Online) { Online = false; }
                server.SessionChanged();
                for (int i = 0; i < wait && !stopping; i += 200) Thread.Sleep(200);
                wait = Math.Min(wait * 2, 60000);
            }
        }

        void Serve(ref int wait)
        {
            byte[] nonce; bool needsKey;
            Socket s = RelayWire.Open(address, key, 8000, () => stopping, out nonce, out needsKey);
            control = s;
            try
            {
                if (needsKey && key == "") throw new RelayException("Tu servidor exige una clave.");
                var at = (IPEndPoint)s.RemoteEndPoint;
                byte[] pub, sig;
                using (CngKey k = Identity(settings)) using (var ec = new ECDsaCng(k))
                {
                    byte[] blob = k.Export(CngKeyBlobFormat.EccPublicBlob);
                    pub = new byte[64]; Buffer.BlockCopy(blob, 8, pub, 0, 64);
                    sig = ec.SignHash(RelayWire.Signed(nonce, pub));
                }
                var ips = new List<string>();
                foreach (IPAddress a in HostServer.LocalAddresses()) ips.Add(a.ToString());
                RelayWire.Send(s, "op", "host", "id", settings.DeviceId, "pub", Convert.ToBase64String(pub), "sig", Convert.ToBase64String(sig), "mac", needsKey ? RelayWire.Mac(key, nonce) : null,
                    "port", port, "tag", settings.DeviceTag, "ips", ips);
                Dictionary<string, object> r = RelayWire.Receive(s);
                RelayWire.Check(r);
                string id = RelayWire.Text(r, "id");
                if (!Target.IsId(id)) throw new InvalidDataException("Respuesta del servidor no válida");
                if (id != settings.DeviceId) { Log.Warn("El número " + settings.DeviceId + " ya era de otro equipo en el servidor: este pasa a tener el " + id); settings.DeviceId = id; settings.Save(); }
                Online = true; Error = ""; wait = 2000;
                Log.Info("Conectado al servidor con el número " + id);
                server.SessionChanged();

                s.ReceiveTimeout = 70000; // el rele llama cada 25 s
                while (!stopping)
                {
                    r = RelayWire.Receive(s);
                    string op = RelayWire.Text(r, "op");
                    if (op == "ping") RelayWire.Send(s, "op", "pong");
                    else if (op == "call") { string token = RelayWire.Text(r, "token"), from = RelayWire.Text(r, "ip"); Util.Start("Llamada", ThreadPriority.Normal, delegate { Answer(at, token, from); }); }
                }
            }
            finally { s.Close(); control = null; }
        }

        void Answer(IPEndPoint at, string token, string from)
        {
            Socket s = null;
            try
            {
                byte[] nonce; bool needsKey;
                s = RelayWire.Greet(Dialer.Connect(new[] { at }, 8000, () => stopping), out nonce, out needsKey);
                RelayWire.Send(s, "op", "accept", "token", token);
                RelayWire.Check(RelayWire.Receive(s));
                RelayWire.KeepAlive(s);
                IPAddress ip;
                server.Take(s, IPAddress.TryParse(from, out ip) ? ip : IPAddress.None, true);
            }
            catch (Exception e) { Log.Warn("No se pudo atender una llamada del servidor: " + e.Message); if (s != null) s.Close(); }
        }

        /// <summary>Clave que identifica a este equipo ante los reles. Se crea la primera vez.</summary>
        static CngKey Identity(Settings s)
        {
            byte[] blob = s.Unprotect(s.DeviceKey);
            if (blob.Length > 0) return CngKey.Import(blob, CngKeyBlobFormat.EccPrivateBlob);
            var p = new CngKeyCreationParameters(); p.ExportPolicy = CngExportPolicies.AllowPlaintextExport;
            using (CngKey k = CngKey.Create(CngAlgorithm.ECDsaP256, null, p)) blob = k.Export(CngKeyBlobFormat.EccPrivateBlob);
            s.DeviceKey = s.Protect(blob); s.Save();
            return CngKey.Import(blob, CngKeyBlobFormat.EccPrivateBlob);
        }

        public void Dispose() { stopping = true; Socket s = control; if (s != null) s.Close(); }
    }

    // ---------------------------------------------------------------- servidor

    /// <summary>El rele en si, para usar un PC con Windows. Para un servidor Linux hay una version equivalente: rele/rele.py.</summary>
    public sealed class RelayServer : IDisposable
    {
        sealed class Online { public string Id, Print, Tag, Ip; public bool Near; public Socket Control; public List<string> Ips; public int Port; public readonly object Gate = new object(); }
        sealed class Call { public Socket Viewer; public double At; }
        sealed class Usage { public double Since; public int Open, Misses, News; }

        const int MaxConnections = 2000, MaxPerIp = 60;
        readonly object gate = new object();
        readonly Dictionary<string, Online> online = new Dictionary<string, Online>();
        readonly Dictionary<string, Call> calls = new Dictionary<string, Call>();
        readonly Dictionary<string, Usage> usage = new Dictionary<string, Usage>();
        readonly HashSet<Socket> open = new HashSet<Socket>();
        readonly Dictionary<string, string> ids; // huella de la clave -> numero
        readonly string file, key;
        readonly Socket listener;
        readonly Discovery.Responder near;
        readonly Timer timer;
        volatile bool stopping;

        public int Port { get; private set; }

        public RelayServer(IPAddress bind, int port, string key, string folder)
        {
            this.key = key ?? "";
            file = Path.Combine(folder, "rele-numeros.json");
            ids = Json.Load<Dictionary<string, string>>(file) ?? new Dictionary<string, string>();
            listener = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            if (bind.AddressFamily == AddressFamily.InterNetworkV6) listener.DualMode = true;
            listener.ExclusiveAddressUse = true;
            try { listener.Bind(new IPEndPoint(bind, port)); listener.Listen(128); } catch { listener.Close(); throw; }
            Port = ((IPEndPoint)listener.LocalEndPoint).Port;
            // Con el mismo numero de puerto, pero en UDP, se deja encontrar por los equipos de su red.
            IPAddress four = bind.Equals(IPAddress.IPv6Any) ? IPAddress.Any : bind;
            if (this.key != "" && four.AddressFamily == AddressFamily.InterNetwork) near = Discovery.AnnounceServer(four, Port, this.key);
            timer = new Timer(delegate { Tick(); }, null, 25000, 25000);
            Util.Start("Servidor: escucha", ThreadPriority.Normal, Accept);
        }

        void Accept()
        {
            while (!stopping)
            {
                Socket s;
                try { s = listener.Accept(); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (stopping) return; Thread.Sleep(50); continue; }
                IPAddress from = ((IPEndPoint)s.RemoteEndPoint).Address;
                string ip = Guard.KeyOf(from), shown = (from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from).ToString();
                lock (gate)
                {
                    Usage u = UsageOf(ip);
                    if (stopping || open.Count >= MaxConnections || u.Open >= MaxPerIp) { s.Close(); continue; }
                    open.Add(s); u.Open++;
                }
                Util.Start("Servidor: conexión", ThreadPriority.Normal, delegate
                {
                    try { Serve(s, ip, shown, Discovery.IsPrivate(from)); }
                    catch (SocketException) { }
                    catch (IOException) { }
                    catch (InvalidDataException) { }
                    catch (ObjectDisposedException) { }
                    finally { s.Close(); lock (gate) { open.Remove(s); UsageOf(ip).Open--; } }
                });
            }
        }

        Usage UsageOf(string ip)
        {
            Usage u;
            if (!usage.TryGetValue(ip, out u)) usage[ip] = u = new Usage();
            if (Clock.Ms - u.Since > 60000) { u.Since = Clock.Ms; u.Misses = 0; u.News = 0; }
            return u;
        }

        void Serve(Socket s, string ip, string shown, bool near)
        {
            s.NoDelay = true; s.ReceiveTimeout = 10000; s.SendTimeout = 10000;
            RelayWire.KeepAlive(s);
            byte[] nonce = Crypto.Random(32);
            Dictionary<string, object> m;
            // Tiempo maximo para presentarse, aunque envien los datos gota a gota.
            using (new Timer(delegate { s.Close(); }, null, 15000, Timeout.Infinite))
            {
                RelayWire.Send(s, "puente", 1, "nonce", Convert.ToBase64String(nonce), "key", key != "");
                m = RelayWire.Receive(s);
            }
            switch (RelayWire.Text(m, "op"))
            {
                case "host": if (Authorized(m, nonce, s)) Host(s, ip, near, m, nonce); break;
                case "call": if (Authorized(m, nonce, s)) Viewer(s, ip, shown, near, m); break;
                case "accept": Join(s, m); break;
                case "test": if (Authorized(m, nonce, s)) RelayWire.Send(s, "ok", true); break;
            }
        }

        bool Authorized(Dictionary<string, object> m, byte[] nonce, Socket s)
        {
            if (key == "" || Util.Equal(Encoding.ASCII.GetBytes(RelayWire.Text(m, "mac")), Encoding.ASCII.GetBytes(RelayWire.Mac(key, nonce)))) return true;
            Thread.Sleep(300);
            RelayWire.Send(s, "error", "clave");
            return false;
        }

        /// <summary>
        /// Numero de un equipo: el que propone, si no es de otro; si lo es, el que ya tenia aqui o uno nuevo. null si desde esa
        /// direccion se estan pidiendo demasiados.
        /// </summary>
        string NumberFor(string print, string wanted, string ip)
        {
            string id;
            bool known = ids.TryGetValue(print, out id), free = Target.IsId(wanted) && !ids.ContainsValue(wanted);
            if (known && (id == wanted || !free)) return id;
            if (++UsageOf(ip).News > 10) return null;
            if (free) id = wanted; else do id = Target.NewId(); while (ids.ContainsValue(id));
            ids[print] = id;
            Json.Save(file, ids);
            return id;
        }

        void Host(Socket s, string ip, bool near, Dictionary<string, object> m, byte[] nonce)
        {
            byte[] pub = RelayWire.Bytes(m, "pub"), sig = RelayWire.Bytes(m, "sig");
            if (pub.Length != 64 || sig.Length != 64 || !Verify(pub, RelayWire.Signed(nonce, pub), sig)) { RelayWire.Send(s, "error", "firma"); return; }
            string print = Convert.ToBase64String(Crypto.Sha256(pub));
            var o = new Online();
            o.Print = print; o.Near = near;
            o.Control = s; o.Ip = ip; o.Ips = RelayWire.Texts(m, "ips"); o.Port = RelayWire.Int(m, "port"); o.Tag = RelayWire.Text(m, "tag");
            Online old = null;
            lock (gate)
            {
                o.Id = NumberFor(print, RelayWire.Text(m, "id"), ip);
                if (o.Id != null)
                {
                    foreach (Online x in online.Values) if (x.Print == print) old = x;
                    if (old != null) online.Remove(old.Id);
                    online[o.Id] = o;
                }
            }
            if (o.Id == null) { RelayWire.Send(s, "error", "espera"); return; }
            if (old != null) old.Control.Close(); // el mismo equipo ha vuelto a conectar
            lock (o.Gate) RelayWire.Send(s, "ok", true, "id", o.Id);
            Log.Info("Servidor: equipo " + o.Id + " disponible desde " + ip);
            try
            {
                s.ReceiveTimeout = 70000;
                while (true) RelayWire.Receive(s); // solo llegan respuestas a los avisos
            }
            finally { lock (gate) { Online now; if (online.TryGetValue(o.Id, out now) && now == o) online.Remove(o.Id); } }
        }

        void Viewer(Socket s, string ip, string shown, bool near, Dictionary<string, object> m)
        {
            string id = RelayWire.Text(m, "id"), token = Convert.ToBase64String(Crypto.Random(16));
            Online o; bool wait;
            var call = new Call(); call.Viewer = s; call.At = Clock.Ms;
            lock (gate)
            {
                Usage u = UsageOf(ip);
                wait = u.Misses >= 20;
                online.TryGetValue(id, out o);
                if (o == null) u.Misses++;
                if (o != null && !wait) calls[token] = call;
            }
            if (wait) { RelayWire.Send(s, "error", "espera"); return; }
            if (o == null) { Thread.Sleep(200); RelayWire.Send(s, "error", "desconectado"); return; }
            // Las direcciones internas solo se dan a quien llama desde la misma red: ahi sirven para conectar directamente.
            bool same = o.Ip == ip || (o.Near && near);
            lock (call) RelayWire.Send(s, "ok", true, "ips", same ? o.Ips : new List<string>(), "port", o.Port, "tag", o.Tag);
            try { lock (o.Gate) RelayWire.Send(o.Control, "op", "call", "token", token, "ip", shown); }
            catch (SocketException) { lock (gate) calls.Remove(token); RelayWire.Send(s, "error", "desconectado"); return; }
            // El hilo de la otra mitad se encarga desde aqui; este solo espera a que termine o caduque.
            lock (call)
            {
                double limit = Clock.Ms + 20000;
                while (call.Viewer != null)
                {
                    int left = (int)(limit - Clock.Ms);
                    if (left <= 0) { lock (gate) calls.Remove(token); RelayWire.Send(s, "error", "desconectado"); return; }
                    Monitor.Wait(call, left);
                }
                while (!Finished(call)) Monitor.Wait(call);
            }
        }

        static bool Finished(Call c) { return c.At < 0; }

        void Join(Socket host, Dictionary<string, object> m)
        {
            Call call;
            string token = RelayWire.Text(m, "token");
            lock (gate) { if (calls.TryGetValue(token, out call)) calls.Remove(token); }
            if (call == null) { RelayWire.Send(host, "error", "token"); return; }
            Socket viewer;
            lock (call) { viewer = call.Viewer; call.Viewer = null; Monitor.PulseAll(call); }
            try
            {
                RelayWire.Send(host, "ok", true);
                RelayWire.Send(viewer, "go", true);
                host.ReceiveTimeout = viewer.ReceiveTimeout = 0; host.SendTimeout = viewer.SendTimeout = 0;
                Thread back = Util.Start("Servidor: vuelta", ThreadPriority.Normal, delegate { Pipe(viewer, host); });
                Pipe(host, viewer);
                back.Join();
            }
            finally { lock (call) { call.At = -1; Monitor.PulseAll(call); } }
        }

        static void Pipe(Socket from, Socket to)
        {
            var b = new byte[64 * 1024];
            try { for (int n; (n = from.Receive(b)) > 0; ) Handshake.SendAll(to, b, n); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            try { to.Shutdown(SocketShutdown.Send); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }

        void Tick()
        {
            List<Online> all;
            lock (gate)
            {
                all = new List<Online>(online.Values);
                foreach (string k in new List<string>(usage.Keys)) if (usage[k].Open == 0 && Clock.Ms - usage[k].Since > 120000) usage.Remove(k);
            }
            foreach (Online o in all) try { lock (o.Gate) RelayWire.Send(o.Control, "op", "ping"); } catch (SocketException) { o.Control.Close(); } catch (ObjectDisposedException) { }
        }

        static bool Verify(byte[] pub, byte[] hash, byte[] sig)
        {
            var blob = new byte[72];
            BitConverter.GetBytes(0x31534345).CopyTo(blob, 0); BitConverter.GetBytes(32).CopyTo(blob, 4); // "ECS1"
            Buffer.BlockCopy(pub, 0, blob, 8, 64);
            try { using (CngKey k = CngKey.Import(blob, CngKeyBlobFormat.EccPublicBlob)) using (var ec = new ECDsaCng(k)) return ec.VerifyHash(hash, sig); }
            catch (CryptographicException) { return false; }
        }

        /// <summary>Deja de atender y corta lo que estuviera pasando por aqui.</summary>
        public void Dispose()
        {
            stopping = true; timer.Dispose(); listener.Close();
            if (near != null) near.Dispose();
            lock (gate) foreach (Socket s in open) s.Close();
        }
    }
}
