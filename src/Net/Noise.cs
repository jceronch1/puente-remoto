// Saludos Noise (https://noiseprotocol.org): dos equipos que ya conocen sus claves publicas acuerdan claves nuevas para cada
// conexion. Con ellos se abre el canal con el servidor de Tailscale (aqui) y se protegen los datos entre equipos (WireGuard.cs).
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace Puente.Net
{
    /// <summary>Lo que recuerda cada lado: un resumen de todo lo dicho y una clave en la que entra todo lo acordado.</summary>
    sealed class Noise
    {
        byte[] hash, chain;

        public Noise(string construction) { hash = chain = Blake2s.Hash(Encoding.ASCII.GetBytes(construction)); }
        public Noise(Noise o) { hash = o.hash; chain = o.chain; }

        public Noise Mix(byte[] said) { hash = Blake2s.Hash(hash, said); return this; }
        public Noise Mix(string said) { return Mix(Encoding.ASCII.GetBytes(said)); }
        public void Blend(byte[] input) { chain = Blake2s.Derive(chain, input, 1)[0]; }

        /// <summary>Mezcla algo que solo saben los dos y da una clave de un solo uso.</summary>
        public byte[] Agree(byte[] common) { byte[][] k = Blake2s.Derive(chain, common, 2); chain = k[0]; return k[1]; }
        public byte[] Agree(byte[] secret, byte[] other)
        {
            byte[] common = Curve25519.Shared(secret, other);
            if (common == null) throw new InvalidDataException("Clave pública no válida");
            return Agree(common);
        }
        /// <summary>Lo mismo con una clave acordada de antemano, que en WireGuard es opcional.</summary>
        public byte[] Agreed(byte[] before) { byte[][] k = Blake2s.Derive(chain, before, 3); chain = k[0]; Mix(k[1]); return k[2]; }

        public byte[] Seal(byte[] key, byte[] plain)
        {
            var b = new byte[plain.Length + ChaCha.TagSize]; Buffer.BlockCopy(plain, 0, b, 0, plain.Length);
            ChaCha.Seal(key, 0, hash, b, 0, plain.Length); Mix(b);
            return b;
        }
        /// <summary>Null si no lo ha cifrado quien debia.</summary>
        public byte[] Open(byte[] key, byte[] box)
        {
            var b = (byte[])box.Clone();
            if (!ChaCha.Open(key, 0, hash, b, 0, b.Length)) return null;
            Mix(box); Array.Resize(ref b, b.Length - ChaCha.TagSize);
            return b;
        }

        /// <summary>Las dos claves de la conexion: la de quien empezo el saludo y la del otro.</summary>
        public byte[][] Split() { return Blake2s.Derive(chain, new byte[0], 2); }
    }

    /// <summary>Conexiones que empiezan como una web normal y cambian a otro protocolo, para pasar por cualquier cortafuegos.</summary>
    static class Web
    {
        /// <summary>
        /// Conecta y, si es segura, comprueba quien contesta. started recibe la conexion en cuanto existe, para poder cortarla. El
        /// tiempo de espera queda puesto en ella: quien la use lo ajusta despues.
        /// </summary>
        public static Stream Connect(IList<IPEndPoint> at, string host, RemoteCertificateValidationCallback check, bool tls, int timeoutMs, Func<bool> cancelled, Action<Socket> started)
        {
            Socket s = Dialer.Connect(at, timeoutMs, cancelled);
            try
            {
                s.NoDelay = true; s.ReceiveTimeout = s.SendTimeout = timeoutMs; started(s);
                Stream stream = new NetworkStream(s, true);
                if (!tls) return stream;
                var t = new SslStream(stream, false, check);
                try { t.AuthenticateAsClient(host, null, SslProtocols.Tls12, false); }
                catch (AuthenticationException e) { throw new IOException("No se puede comprobar que " + host + " es quien dice ser: " + e.Message); }
                return t;
            }
            catch { s.Close(); throw; }
        }

        /// <summary>Envia una peticion y da la primera linea de la respuesta, sin leer mas alla de sus cabeceras.</summary>
        static string Ask(Stream s, string request)
        {
            byte[] b = Encoding.ASCII.GetBytes(request + "\r\n\r\n"); s.Write(b, 0, b.Length); s.Flush();
            var head = new StringBuilder();
            while (head.Length < 16384 && !(head.Length >= 4 && head[head.Length - 1] == '\n' && head[head.Length - 3] == '\n'))
            {
                int c = s.ReadByte(); if (c < 0) break;
                head.Append((char)c);
            }
            string first = head.ToString().Split('\r')[0];
            return first == "" ? "ha cerrado la conexión" : first;
        }

        /// <summary>Pide el cambio de protocolo: lo que se lea despues ya es del otro.</summary>
        public static void Upgrade(Stream s, string host, string request)
        {
            string first = Ask(s, request);
            if (!first.StartsWith("HTTP/1.1 101", StringComparison.Ordinal)) throw new IOException(host + " no lo admite: " + first);
        }

        /// <summary>Un texto corto. La conexion ya no sirve para mas.</summary>
        public static string Get(Stream s, string host, string path)
        {
            string first = Ask(s, "GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nConnection: close");
            if (first.IndexOf(" 200", StringComparison.Ordinal) != 8) throw new IOException(host + ": " + first);
            var m = new MemoryStream(); int c; while ((c = s.ReadByte()) >= 0 && m.Length < 65536) m.WriteByte((byte)c);
            return Encoding.UTF8.GetString(m.ToArray());
        }
    }

    /// <summary>
    /// Canal con el servidor de coordinacion (protocolo ts2021 de Tailscale), encima de una conexion cualquiera. Los dos se
    /// identifican con su clave.
    /// </summary>
    sealed class ControlChannel
    {
        const int MaxFrame = 4096, Head = 3, MaxPlain = MaxFrame - Head - ChaCha.TagSize;
        const byte Initiation = 1, Response = 2, Failure = 3, Record = 4;

        /// <summary>Lo que envia el equipo al empezar: 101 bytes.</summary>
        public sealed class Greeting
        {
            readonly byte[] secret, own; readonly Noise noise;
            public readonly byte[] Message = new byte[101];

            public Greeting(byte[] machine, byte[] server, int version)
            {
                secret = machine; own = Curve25519.NewPrivate(); byte[] shown = Curve25519.Public(own);
                noise = new Noise("Noise_IK_25519_ChaChaPoly_BLAKE2s").Mix("Tailscale Control Protocol v" + version).Mix(server);
                Message[0] = (byte)(version >> 8); Message[1] = (byte)version; Message[2] = Initiation; Message[4] = 96;
                noise.Mix(shown);
                byte[] who = noise.Seal(noise.Agree(own, server), Curve25519.Public(machine)), proof = noise.Seal(noise.Agree(machine, server), new byte[0]);
                Buffer.BlockCopy(shown, 0, Message, 5, 32); Buffer.BlockCopy(who, 0, Message, 37, 48); Buffer.BlockCopy(proof, 0, Message, 85, 16);
            }

            /// <summary>Lee la respuesta y da el canal ya abierto.</summary>
            public ControlChannel Finish(Stream s)
            {
                var c = new ControlChannel(s); byte[] head = c.Take(Head); int n = head[1] << 8 | head[2];
                if (n > MaxFrame) throw new IOException("Respuesta no válida de Tailscale");
                byte[] b = c.Take(n);
                if (head[0] == Failure) throw new IOException("Tailscale: " + Encoding.UTF8.GetString(b));
                if (head[0] != Response || n != 48) throw new IOException("Respuesta no válida de Tailscale");
                byte[] other = Part(b, 0, 32); noise.Mix(other); noise.Agree(own, other);
                if (noise.Open(noise.Agree(secret, other), Part(b, 32, 16)) == null) throw new IOException("El servidor de Tailscale no ha demostrado quién es");
                byte[][] k = noise.Split(); c.send = k[0]; c.receive = k[1];
                return c;
            }
        }

        readonly Stream net; byte[] send, receive; ulong sent, received;
        readonly byte[] outgoing = new byte[MaxFrame], incoming = new byte[MaxFrame]; int at, end;

        ControlChannel(Stream s) { net = s; }

        internal static byte[] Part(byte[] b, int at, int n) { var c = new byte[n]; Buffer.BlockCopy(b, at, c, 0, n); return c; }
        byte[] Take(int n) { var b = new byte[n]; Take(b, n); return b; }
        void Take(byte[] b, int n) { for (int i = 0; i < n; ) { int c = net.Read(b, i, n - i); if (c <= 0) throw new EndOfStreamException("Tailscale ha cerrado la conexión"); i += c; } }

        // El numero de cada trama va del byte mas alto al mas bajo, al reves que en WireGuard.
        static ulong Turn(ulong v) { ulong r = 0; for (int i = 0; i < 8; i++) { r = r << 8 | v & 255; v >>= 8; } return r; }

        /// <summary>Solo un hilo a la vez.</summary>
        public void Write(byte[] b, int from, int count)
        {
            while (count > 0)
            {
                int n = Math.Min(count, MaxPlain), c = n + ChaCha.TagSize;
                outgoing[0] = Record; outgoing[1] = (byte)(c >> 8); outgoing[2] = (byte)c;
                Buffer.BlockCopy(b, from, outgoing, Head, n); ChaCha.Seal(send, Turn(sent++), null, outgoing, Head, n);
                net.Write(outgoing, 0, Head + c);
                from += n; count -= n;
            }
            net.Flush();
        }

        readonly byte[] head = new byte[Head];
        /// <summary>Lo que haya, al menos un byte. Solo un hilo a la vez.</summary>
        public int Read(byte[] b, int to, int count)
        {
            while (at == end)
            {
                Take(head, Head); int n = head[1] << 8 | head[2];
                if (head[0] != Record || n < ChaCha.TagSize || n > MaxFrame) throw new IOException("Trama no válida de Tailscale");
                Take(incoming, n);
                if (!ChaCha.Open(receive, Turn(received++), null, incoming, 0, n)) throw new IOException("Trama no auténtica de Tailscale");
                at = 0; end = n - ChaCha.TagSize;
            }
            int c = Math.Min(count, end - at); Buffer.BlockCopy(incoming, at, b, to, c); at += c;
            return c;
        }
    }
}
