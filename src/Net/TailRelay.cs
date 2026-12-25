// Servidores de reserva de Tailscale (DERP). Cada equipo esta siempre conectado al mas cercano, y por el le llegan los paquetes de
// quien no consigue verse directamente con el. El servidor solo los pasa: van cifrados de un equipo al otro.
//
//   trama  clase (1), tamano (4, del byte mas alto al mas bajo), contenido
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Puente.Net
{
    sealed class TailRelay : IDisposable
    {
        const int ServerKey = 1, ClientInfo = 2, ServerInfo = 3, SendPacket = 4, Packet = 5, Preferred = 7, PeerGone = 8, Ping = 0x12, Pong = 0x13;
        const int MaxFrame = 1 << 20, MaxPacket = 65536, MaxWaiting = 128, SilenceMs = 130000;
        static readonly byte[] magic = { 0x44, 0x45, 0x52, 0x50, 0xF0, 0x9F, 0x94, 0x91 };

        /// <summary>De quien (su clave, en los primeros 32 bytes) y que. En el hilo que recibe: no guardar las matrices.</summary>
        public delegate void Arrival(TailRelay from, byte[] who, byte[] data, int size);

        public readonly int Region;
        readonly TailRegion region; readonly byte[] secret; readonly Arrival arrived;
        readonly object gate = new object(); readonly Queue<byte[]> waiting = new Queue<byte[]>();
        volatile bool closed, home; volatile Socket socket; bool wanted; double heard;
        /// <summary>Se puede enviar por el ya mismo.</summary>
        public volatile bool Ready;
        /// <summary>Veces seguidas que no se ha podido conectar.</summary>
        public volatile int Fails;
        /// <summary>Ultima vez que ha hecho falta.</summary>
        public double Used = Clock.Ms;

        public TailRelay(TailRegion region, byte[] secret, Arrival arrived)
        {
            Region = region.Id; this.region = region; this.secret = secret; this.arrived = arrived;
            Util.Start("Tailscale reserva", ThreadPriority.AboveNormal, Run);
        }

        /// <summary>El de este equipo: conectado siempre, por si alguien le busca.</summary>
        public bool Home
        {
            get { return home; }
            set { lock (gate) { if (home == value) return; home = value; if (Ready) waiting.Enqueue(Frame(Preferred, new[] { (byte)(value ? 1 : 0) }, null, 0)); Monitor.PulseAll(gate); } }
        }

        static byte[] Frame(int kind, byte[] first, byte[] then, int size)
        {
            int n = first.Length + size; var f = new byte[5 + n]; f[0] = (byte)kind; f[1] = (byte)(n >> 24); f[2] = (byte)(n >> 16); f[3] = (byte)(n >> 8); f[4] = (byte)n;
            Buffer.BlockCopy(first, 0, f, 5, first.Length); if (size > 0) Buffer.BlockCopy(then, 0, f, 5 + first.Length, size);
            return f;
        }

        /// <summary>Envia algo a quien tenga esa clave, si esta conectado a este servidor. Si no da abasto, se pierde.</summary>
        public void Send(byte[] to, byte[] data, int size)
        {
            Used = Clock.Ms;
            lock (gate)
            {
                if (waiting.Count >= MaxWaiting) return;
                waiting.Enqueue(Frame(SendPacket, to, data, size)); wanted = true; Monitor.PulseAll(gate);
            }
        }

        void Run()
        {
            while (true)
            {
                lock (gate) { while (!closed && !home && !wanted) Monitor.Wait(gate); if (closed) return; }
                try { Serve(); if (!closed) Log.Info("Se ha cerrado la reserva de Tailscale en " + region.Name); }
                catch (IOException e) { Failed(e.Message); }
                catch (SocketException e) { Failed(e.Message); }
                catch (ObjectDisposedException) { }
                Ready = false; socket = null;
                lock (gate)
                {
                    waiting.Clear(); wanted = false;
                    if (!closed && Fails > 0) Monitor.Wait(gate, Math.Min(250 << Fails, 15000)); // Home y Send tambien despiertan: no importa
                }
            }
        }
        void Failed(string why) { if (closed) return; if (Fails++ == 0) Log.Warn("Reserva de Tailscale en " + region.Name + ": " + why); }

        static void Take(Stream s, byte[] b, int n) { for (int i = 0; i < n; ) { int c = s.Read(b, i, n - i); if (c <= 0) throw new EndOfStreamException("ha cerrado la conexión"); i += c; } }

        Stream Connect()
        {
            // Van por orden de preferencia: al siguiente solo se va si falla el anterior.
            var some = region.Servers.FindAll(x => !x.OnlyStun); if (some.Count == 0) throw new IOException("no tiene servidores");
            TailServer s = some[Fails % some.Count]; var at = new List<IPEndPoint>(); IPAddress a;
            // "none" es que no tiene. Si no dice sus direcciones, se busca por su nombre.
            foreach (string t in new[] { s.Four, s.Six }) if (IPAddress.TryParse(t, out a)) at.Add(new IPEndPoint(a, s.Port));
            if (at.Count == 0) at = Dialer.Resolve(s.Host, s.Port);
            RemoteCertificateValidationCallback check = delegate(object o, System.Security.Cryptography.X509Certificates.X509Certificate c, System.Security.Cryptography.X509Certificates.X509Chain chain, SslPolicyErrors wrong)
            {
                const string raw = "sha256-raw:"; // el suyo y ningun otro
                if (s.Cert.StartsWith(raw, StringComparison.Ordinal)) using (SHA256 h = SHA256.Create()) return c != null && TailBook.Hex(h.ComputeHash(c.GetRawCertData())) == s.Cert.Substring(raw.Length);
                return wrong == SslPolicyErrors.None || (s.Insecure && TailscaleNode.TestControl != null); // en las pruebas no hay certificados de verdad
            };
            Stream net = Web.Connect(at, s.Host, null, false, 10000, () => closed, x => { socket = x; if (closed) x.Close(); });
            try { var safe = new Tls(net, s.Host, check); Web.Upgrade(safe, s.Host, "GET /derp HTTP/1.1\r\nHost: " + s.Host + "\r\nConnection: Upgrade\r\nUpgrade: DERP"); return safe; }
            catch { net.Close(); throw; }
        }

        void Serve()
        {
            using (Stream s = Connect())
            {
                var head = new byte[5]; var who = new byte[32]; var data = new byte[MaxPacket];
                // Cada uno demuestra que tiene su clave cifrando algo para la del otro.
                Take(s, head, 5); int n = Size(head); if (head[0] != ServerKey || n < 40 || n > 1024) throw new IOException("no es un servidor de reserva");
                Take(s, data, n); for (int i = 0; i < magic.Length; i++) if (data[i] != magic[i]) throw new IOException("no es un servidor de reserva");
                byte[] key = ChaCha.BoxKey(secret, ControlChannel.Part(data, 8, 32)), about = Encoding.ASCII.GetBytes("{\"version\":2,\"CanAckPings\":true}"); if (key == null) throw new IOException("su clave no vale");
                byte[] box = ChaCha.Box(key, about, about.Length), hello = Frame(ClientInfo, Curve25519.Public(secret), box, box.Length); s.Write(hello, 0, hello.Length); s.Flush();
                Take(s, head, 5); n = Size(head); if (head[0] != ServerInfo || n > data.Length) throw new IOException("no admite a este equipo");
                Take(s, data, n); if (ChaCha.Unbox(key, data, 0, n) == null) throw new IOException("no ha demostrado quién es");
                bool over = false; heard = Clock.Ms;
                lock (gate)
                {
                    if (closed) return;
                    if (home) { byte[] f = Frame(Preferred, new byte[] { 1 }, null, 0); s.Write(f, 0, f.Length); }
                    Ready = true; Fails = 0;
                }
                Log.Info("Conectado con la reserva de Tailscale en " + (region.Name != "" ? region.Name : "la región " + region.Id));
                socket.ReceiveTimeout = SilenceMs;
                Util.Start("Tailscale reserva envía", ThreadPriority.AboveNormal, delegate
                {
                    var b = new byte[16384];
                    try
                    {
                        while (true)
                        {
                            int c = 0; byte[] big = null;
                            lock (gate)
                            {
                                while (!over && !closed && waiting.Count == 0) Monitor.Wait(gate);
                                if (over || closed) return;
                                while (waiting.Count > 0 && c + waiting.Peek().Length <= b.Length) { byte[] f = waiting.Dequeue(); Buffer.BlockCopy(f, 0, b, c, f.Length); c += f.Length; }
                                if (c == 0) big = waiting.Dequeue();
                            }
                            if (big != null) s.Write(big, 0, big.Length); else s.Write(b, 0, c);
                        }
                    }
                    catch (IOException) { s.Close(); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { } // cerrada mientras se escribia
                });
                try
                {
                    while (true)
                    {
                        Take(s, head, 5); n = Size(head); heard = Clock.Ms;
                        if (head[0] == Packet && n >= 32 && n - 32 <= data.Length) { Take(s, who, 32); Take(s, data, n - 32); if (n > 32) arrived(this, who, data, n - 32); continue; }
                        if (n < 0 || n > MaxFrame) throw new IOException("trama no válida");
                        for (int left = n; left > 0; ) { int c = Math.Min(left, data.Length); Take(s, data, c); left -= c; }
                        if (head[0] == Ping && n == 8) lock (gate) { waiting.Enqueue(Frame(Pong, ControlChannel.Part(data, 0, 8), null, 0)); Monitor.PulseAll(gate); }
                    }
                }
                finally { lock (gate) { over = true; Monitor.PulseAll(gate); } }
            }
        }

        static int Size(byte[] h) { return h[1] << 24 | h[2] << 16 | h[3] << 8 | h[4]; }

        /// <summary>La red ha cambiado: si no contesta enseguida, se vuelve a conectar.</summary>
        public void Check()
        {
            Socket s = socket; if (s == null || !Ready) { lock (gate) Monitor.PulseAll(gate); return; }
            double asked = Clock.Ms; lock (gate) { waiting.Enqueue(Frame(Ping, new byte[8], null, 0)); Monitor.PulseAll(gate); }
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(4000); if (heard < asked && socket == s) { Fails = 0; s.Close(); } });
        }

        public void Dispose() { closed = true; lock (gate) Monitor.PulseAll(gate); Socket s = socket; if (s != null) s.Close(); }
    }
}
