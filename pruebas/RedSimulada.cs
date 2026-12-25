// Un Internet de mentira dentro de este proceso: casas con su router (traduccion de direcciones y cortafuegos de varios tipos),
// caudal, retardo, colas y perdidas, y una red publica de equipos como la de BitTorrent, con muchos que no contestan.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using Puente.Net;

namespace Puente.Pruebas
{
    /// <summary>A quien deja entrar un router: a cualquiera, a la direccion con la que ya se ha hablado, o solo a esa direccion y puerto.</summary>
    enum Filtro { Ninguno, Direccion, Puerto }

    sealed class RedSimulada : IDisposable
    {
        struct Suceso { public double At; public long Orden; public Action Que; }

        public sealed class Casa
        {
            public string Nombre = "";
            public IPAddress Ip4, Ip6;
            public Filtro Filtro = Filtro.Puerto;
            public bool PuertoPorDestino;    // el router usa un puerto distinto para cada destino
            public int Direcciones = 1;      // la operadora reparte las salidas entre varias
            public double Subida, Bajada;    // Mbps; 0 es sin limite
            public double Retardo = 10, Variacion, Cola = 150; // ms
            public double Perdida;           // de 0 a 1, en cada sentido
            public bool Cortada;
            internal double subeLibre, bajaLibre;
            internal readonly Dictionary<Ep, Puerto> salidas = new Dictionary<Ep, Puerto>();
            internal readonly Dictionary<string, Ep> traducidas = new Dictionary<string, Ep>();
            internal readonly Dictionary<string, bool> abiertas = new Dictionary<string, bool>();
            internal int siguiente = 20000;
            public long Enviados, Perdidos;
        }

        public sealed class Puerto : Datagrams
        {
            readonly RedSimulada red; public readonly Casa Casa; public readonly int Local; internal volatile bool cerrado;
            public Puerto(RedSimulada red, Casa casa) { this.red = red; Casa = casa; Local = Interlocked.Increment(ref red.puertos); }
            public override bool Has(bool six) { return six ? Casa.Ip6 != null : Casa.Ip4 != null; }
            public override int Port(bool six) { return Local; }
            public override void Send(Ep to, byte[] data, int size) { if (!cerrado) red.Enviar(this, to, data, size); }
            public override void Dispose() { cerrado = true; }
        }

        readonly List<Suceso> monton = new List<Suceso>();
        readonly Dictionary<Ep, Action<Ep, byte[], int>> publicos = new Dictionary<Ep, Action<Ep, byte[], int>>();
        readonly List<Casa> casas = new List<Casa>();
        readonly Random azar = new Random(Environment.TickCount ^ System.Diagnostics.Process.GetCurrentProcess().Id * 7919);
        long orden; internal int puertos = 50000; volatile bool fin;

        public RedSimulada() { var t = Util.Start("red simulada", ThreadPriority.Highest, Repartir); }

        public Casa Nueva(string nombre, Action<Casa> como = null)
        {
            var c = new Casa(); c.Nombre = nombre;
            lock (monton) { casas.Add(c); c.Ip4 = IPAddress.Parse("198.51.100." + casas.Count); }
            if (como != null) como(c);
            return c;
        }
        public Datagrams Abrir(Casa c) { return new Puerto(this, c); }
        /// <summary>Su router se reinicia: olvida lo que tenia abierto y la operadora le da otra direccion.</summary>
        public void Reiniciar(Casa c, string ip) { lock (monton) { c.Ip4 = IPAddress.Parse(ip); c.traducidas.Clear(); c.salidas.Clear(); c.abiertas.Clear(); } }

        public static readonly Ep EcoEn = new Ep(IPAddress.Parse("192.0.2.1"), 7);
        /// <summary>Un equipo publico que avisa de con que direccion le llega cada paquete y de su primer byte.</summary>
        public void Eco(Action<Ep, int> que) { lock (monton) publicos[EcoEn] = (de, d, n) => que(de, d[0]); }

        /// <summary>Un servidor publico que contesta a cada paquete.</summary>
        public void Servidor(Ep en, double retardo, Func<Ep, byte[], int, byte[]> que)
        {
            lock (monton) publicos[en] = (de, d, n) => { byte[] r = que(de, d, n); if (r != null) Programar(Clock.Ms + retardo, () => Llegar(en, de, r)); };
        }

        // ------------------------------------------------------------ paquetes

        void Enviar(Puerto p, Ep to, byte[] data, int size)
        {
            Casa c = p.Casa; var copia = new byte[size]; Buffer.BlockCopy(data, 0, copia, 0, size);
            lock (monton)
            {
                if (!p.Has(to.Six) || c.Cortada) return;
                Ep fuera = Traducir(c, p, to);
                if (c.Filtro != Filtro.Ninguno) c.abiertas[fuera + (c.Filtro == Filtro.Puerto ? ">" + to : ">" + to.Address)] = true;
                double at = Pasar(c, ref c.subeLibre, c.Subida, size); if (at < 0) return;
                Programar(at + c.Retardo + azar.NextDouble() * c.Variacion, () => Llegar(fuera, to, copia));
            }
        }

        // Cuando sale por un enlace con ese caudal, o -1 si no cabe en la cola o se pierde.
        double Pasar(Casa c, ref double libre, double mbps, int size)
        {
            double now = Clock.Ms; c.Enviados++;
            if (c.Perdida > 0 && azar.NextDouble() < c.Perdida) { c.Perdidos++; return -1; }
            if (mbps == 0) return now;
            if (libre - now > c.Cola) { c.Perdidos++; return -1; }
            return libre = Math.Max(libre, now) + (size + 28) / (mbps * 125);
        }

        Ep Traducir(Casa c, Puerto p, Ep to)
        {
            if (to.Six) { var yo = new Ep(c.Ip6, p.Local); c.salidas[yo] = p; return yo; } // en IPv6 no se traduce
            string key = p.Local + (c.PuertoPorDestino ? ">" + to : c.Direcciones > 1 ? ">" + to.Address : "");
            Ep fuera;
            if (c.traducidas.TryGetValue(key, out fuera)) return fuera;
            byte[] ip = c.Ip4.GetAddressBytes(); if (c.Direcciones > 1) ip[3] = (byte)(ip[3] + azar.Next(c.Direcciones));
            fuera = new Ep(new IPAddress(ip), c.PuertoPorDestino ? 20000 + azar.Next(40000) : c.Direcciones > 1 ? p.Local : c.siguiente++);
            c.traducidas[key] = fuera; c.salidas[fuera] = p;
            return fuera;
        }

        void Llegar(Ep de, Ep a, byte[] data)
        {
            Action<Ep, byte[], int> nodo; Puerto p = null;
            lock (monton)
            {
                if (!publicos.TryGetValue(a, out nodo))
                {
                    Casa c = casas.Find(x => x.salidas.ContainsKey(a)); if (c == null || c.Cortada) return;
                    p = c.salidas[a];
                    if (c.Filtro != Filtro.Ninguno && !c.abiertas.ContainsKey(a + (c.Filtro == Filtro.Puerto ? ">" + de : ">" + de.Address))) return;
                    double at = Pasar(c, ref c.bajaLibre, c.Bajada, data.Length); if (at < 0) return;
                    Programar(at + c.Retardo, delegate { Action<Ep, byte[], int> h = p.Received; if (h != null && !p.cerrado) h(de, data, data.Length); });
                    return;
                }
            }
            nodo(de, data, data.Length);
        }

        // ------------------------------------------------------------ tiempo

        static bool Antes(Suceso a, Suceso b) { return a.At < b.At || (a.At == b.At && a.Orden < b.Orden); }

        void Programar(double at, Action que)
        {
            lock (monton)
            {
                var s = new Suceso(); s.At = at; s.Orden = orden++; s.Que = que; monton.Add(s);
                int i = monton.Count - 1;
                while (i > 0 && Antes(s, monton[(i - 1) / 2])) { monton[i] = monton[(i - 1) / 2]; i = (i - 1) / 2; }
                monton[i] = s;
            }
        }

        void Repartir()
        {
            while (!fin)
            {
                Action que = null; double falta = 1;
                lock (monton)
                {
                    if (monton.Count > 0 && (falta = monton[0].At - Clock.Ms) <= 0)
                    {
                        que = monton[0].Que; Suceso s = monton[monton.Count - 1]; monton.RemoveAt(monton.Count - 1);
                        if (monton.Count > 0)
                        {
                            int i = 0;
                            while (true) { int h = 2 * i + 1; if (h >= monton.Count) break; if (h + 1 < monton.Count && Antes(monton[h + 1], monton[h])) h++; if (!Antes(monton[h], s)) break; monton[i] = monton[h]; i = h; }
                            monton[i] = s;
                        }
                    }
                }
                if (que != null) que(); else if (falta > 1.1) Thread.Sleep(1); else Thread.SpinWait(100);
            }
        }

        public void Dispose() { fin = true; }

        // ------------------------------------------------------------ red publica

        sealed class Nodo { public byte[] Id; public Ep At; public bool Vivo; public readonly Dictionary<string, List<Ep>> Guardado = new Dictionary<string, List<Ep>>(); }
        readonly List<Nodo> nodos = new List<Nodo>();

        /// <summary>Crea la red de equipos y da los que sirven de entrada.</summary>
        public List<Ep> Publica(int cuantos, double vivos, bool six)
        {
            var entrada = new List<Ep>();
            for (int i = 0; i < cuantos; i++)
            {
                var n = new Nodo(); n.Id = Crypto.Random(20); n.Vivo = i < 3 || azar.NextDouble() < vivos;
                n.At = new Ep(IPAddress.Parse(six ? "2001:db8:" + (i + 1).ToString("x") + "::1" : "203." + (i / 250) + ".113." + (i % 250 + 1)), 6881);
                lock (monton) { nodos.Add(n); publicos[n.At] = (de, d, s) => Contestar(n, de, d, s); }
                if (i < 3) entrada.Add(n.At);
            }
            return entrada;
        }

        void Contestar(Nodo n, Ep de, byte[] data, int size)
        {
            Dictionary<string, object> m = Bencode.Read(data, size), a = Bencode.Dict(m, "a"); byte[] t = Bencode.Bytes(m, "t"), key = Bencode.Bytes(a, "info_hash");
            string que = System.Text.Encoding.ASCII.GetString(Bencode.Bytes(m, "q") ?? new byte[0]);
            if (!n.Vivo || key == null) return;
            string k = Convert.ToBase64String(key);
            byte[] permiso = Crypto.Sha256(de.Address.GetAddressBytes(), n.Id, key).Take(8).ToArray(); object[] r;
            if (que == "announce_peer")
            {
                if (!Util.Equal(Bencode.Bytes(a, "token"), permiso)) return;
                object port, implied; a.TryGetValue("port", out port); bool mine = a.TryGetValue("implied_port", out implied) && (long)implied == 1;
                List<Ep> l; if (!n.Guardado.TryGetValue(k, out l)) n.Guardado[k] = l = new List<Ep>();
                Ep e = mine ? de : de.With((int)(long)port); if (!l.Contains(e)) l.Add(e);
                r = new object[] { "id", n.Id };
            }
            else
            {
                // Como en la de verdad, cada uno conoce a los que contestan y a unos cuantos que ya no.
                List<Nodo> cerca; lock (monton) cerca = nodos.Where(x => x.At.Six == n.At.Six && x != n && (x.Vivo || (x.Id[1] ^ n.Id[1]) % 5 < 2)).OrderBy(x => Convert.ToBase64String(new byte[0]) + Lejos(x.Id, key), StringComparer.Ordinal).Take(8).ToList();
                var b = new List<byte>(); foreach (Nodo x in cerca) { b.AddRange(x.Id); b.AddRange(x.At.Compact()); }
                List<Ep> l; List<byte[]> v = n.Guardado.TryGetValue(k, out l) ? l.Select(x => x.Compact()).ToList() : null;
                r = de.Six ? new object[] { "id", n.Id, "nodes6", b.ToArray(), "token", permiso, "values", v } : new object[] { "id", n.Id, "nodes", b.ToArray(), "token", permiso, "values", v };
            }
            Packet p = Bencode.Write(new Packet(1000), "ip", de.Compact(), "r", r, "t", t, "y", "r");
            var copia = new byte[p.Size]; Buffer.BlockCopy(p.Data, 0, copia, 0, p.Size);
            Ep yo = n.At; Programar(Clock.Ms + 10 + azar.Next(60), () => Llegar(yo, de, copia));
        }

        static string Lejos(byte[] a, byte[] b) { var d = new byte[20]; for (int i = 0; i < 20; i++) d[i] = (byte)(a[i] ^ b[i]); return BitConverter.ToString(d); }

        public int Guardan(byte[] key) { string k = Convert.ToBase64String(key); return nodos.Count(n => n.Guardado.ContainsKey(k)); }
    }
}
