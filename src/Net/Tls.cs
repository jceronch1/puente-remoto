// Conexion segura (TLS 1.3, RFC 8446) con los servidores de reserva de Tailscale. La de Windows no sirve con ellos: junto a su
// certificado envian otro de una clase (Ed25519) que Windows no entiende, y entonces corta. Aqui solo hay una manera de cifrar,
// X25519 con ChaCha20-Poly1305, que esos servidores siempre admiten. Quien es el servidor lo sigue decidiendo Windows, con los
// certificados en los que confia. Lo que pasa por aqui, ademas, ya va cifrado de equipo a equipo.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Puente.Net
{
    sealed class Tls : Stream
    {
        const int Head = 5, MaxPlain = 16384, MaxRecord = MaxPlain + 256;
        const byte Change = 20, Alert = 21, Handshake = 22, Content = 23;
        const byte ServerHello = 2, Ticket = 4, Extensions = 8, Certificates = 11, Verify = 15, Finished = 20, Update = 24;
        static readonly byte[] none = new byte[0];

        // ------------------------------------------------------------ claves

        static byte[] Join(params byte[][] parts) { int n = 0; foreach (byte[] p in parts) n += p.Length; var b = new byte[n]; n = 0; foreach (byte[] p in parts) { Buffer.BlockCopy(p, 0, b, n, p.Length); n += p.Length; } return b; }
        static byte[] Part(byte[] b, int at, int n) { return ControlChannel.Part(b, at, n); }

        // HKDF: de una clave salen otras, cada una con su nombre. Ninguna pasa de 32 bytes, asi que basta una vuelta.
        static byte[] Expand(byte[] secret, string label, byte[] context, int n)
        {
            byte[] name = Encoding.ASCII.GetBytes("tls13 " + label);
            return Part(Crypto.Hmac(secret, new byte[] { 0, (byte)n, (byte)name.Length }, name, new[] { (byte)context.Length }, context, new byte[] { 1 }), 0, n);
        }

        // Las de un sentido.
        sealed class Way
        {
            readonly byte[] extra = new byte[Head]; byte[] secret, key; uint first; ulong rest, count;
            public Way(byte[] secret) { Set(secret); }
            void Set(byte[] s) { secret = s; key = Expand(s, "key", none, 32); byte[] iv = Expand(s, "iv", none, 12); first = BitConverter.ToUInt32(iv, 0); rest = BitConverter.ToUInt64(iv, 4); count = 0; }
            public void Next() { Set(Expand(secret, "traffic upd", none, 32)); }
            public byte[] Proof(byte[] hash) { return Crypto.Hmac(Expand(secret, "finished", none, 32), hash); }
            ulong Nonce() { ulong v = count++, r = 0; for (int i = 0; i < 8; i++) { r = r << 8 | v & 255; v >>= 8; } return rest ^ r; }
            // La cabecera, al principio de b, tambien va firmada.
            public void Seal(byte[] b, int n) { Buffer.BlockCopy(b, 0, extra, 0, Head); ChaCha.Seal(key, Nonce(), extra, b, Head, n, first); }
            public bool Open(byte[] b, int n) { Buffer.BlockCopy(b, 0, extra, 0, Head); return ChaCha.Open(key, Nonce(), extra, b, Head, n, first); }
        }

        // ------------------------------------------------------------ mensajes

        static byte[] Short(params int[] v) { var b = new byte[2 * v.Length]; for (int i = 0; i < v.Length; i++) { b[2 * i] = (byte)(v[i] >> 8); b[2 * i + 1] = (byte)v[i]; } return b; }
        // Con su longitud delante, en tantos bytes.
        static byte[] Sized(int bytes, params byte[][] parts) { byte[] b = Join(parts), c = new byte[bytes + b.Length]; for (int i = 0; i < bytes; i++) c[i] = (byte)(b.Length >> 8 * (bytes - 1 - i)); Buffer.BlockCopy(b, 0, c, bytes, b.Length); return c; }
        static byte[] Extension(int kind, params byte[][] parts) { return Join(Short(kind), Sized(2, parts)); }

        sealed class Cursor
        {
            readonly byte[] b; int at; readonly int end;
            public Cursor(byte[] b, int at, int end) { this.b = b; this.at = at; this.end = end; }
            public bool More { get { return at < end; } }
            public int Number(int bytes) { Need(bytes); int v = 0; for (; bytes > 0; bytes--) v = v << 8 | b[at++]; return v; }
            public byte[] Take(int n) { Need(n); at += n; return Part(b, at - n, n); }
            public Cursor Sized(int bytes) { int n = Number(bytes); Need(n); at += n; return new Cursor(b, at - n, at); }
            public byte[] Rest() { return Take(end - at); }
            void Need(int n) { if (n < 0 || n > end - at) throw new IOException("Mensaje cortado en la conexión segura"); }
        }

        // ------------------------------------------------------------ registros

        readonly Stream net; Way send, receive; bool greeting = true;
        readonly byte[] outgoing = new byte[Head + MaxRecord], incoming = new byte[Head + MaxRecord];
        byte kind; int at, end;                      // lo que queda por leer del ultimo registro
        byte[] half = none;                          // mensajes del saludo que aun no estan enteros

        void Take(byte[] b, int from, int n) { while (n > 0) { int c = net.Read(b, from, n); if (c <= 0) throw new EndOfStreamException("ha cerrado la conexión"); from += c; n -= c; } }

        // Lee otro: su clase queda en kind, y su contenido, entre at y end.
        void Next()
        {
            while (true)
            {
                Take(incoming, 0, Head); kind = incoming[0]; int n = incoming[3] << 8 | incoming[4]; if (n > MaxRecord || incoming[1] != 3) throw new IOException("Registro no válido en la conexión segura");
                Take(incoming, Head, n); at = Head; end = Head + n;
                if (kind == Change && greeting && n == 1) continue; // no significa nada: lo envian para parecerse al TLS anterior
                if (receive != null)
                {
                    if (kind != Content || !receive.Open(incoming, n)) throw new IOException("Alguien ha tocado la conexión segura");
                    // La clase de verdad va al final, detras puede haber ceros de relleno.
                    end -= ChaCha.TagSize; while (end > Head && incoming[end - 1] == 0) end--;
                    if (end == Head) throw new IOException("Registro vacío en la conexión segura"); kind = incoming[--end];
                }
                if (end - at > MaxPlain) throw new IOException("Registro no válido en la conexión segura");
                if (kind == Alert) { int why = end - at == 2 ? incoming[at + 1] : -1; at = end; if (why == 0 && !greeting) throw new EndOfStreamException("ha cerrado la conexión"); throw new IOException("El servidor ha rechazado la conexión segura (" + why + ")"); }
                return;
            }
        }

        // Con outgoing. El contenido ya esta en su sitio.
        void Put(byte what, int n)
        {
            outgoing[0] = what; outgoing[1] = 3; outgoing[2] = 3;
            if (send != null && what != Change) { outgoing[Head + n] = what; outgoing[0] = Content; n += 1 + ChaCha.TagSize; }
            outgoing[3] = (byte)(n >> 8); outgoing[4] = (byte)n;
            if (send != null && what != Change) send.Seal(outgoing, n - ChaCha.TagSize);
            net.Write(outgoing, 0, Head + n);
        }
        void Say(byte what, byte[] b) { lock (outgoing) { Buffer.BlockCopy(b, 0, outgoing, Head, b.Length); Put(what, b.Length); } }

        // El siguiente mensaje del saludo, si ya esta entero: clase (1), longitud (3) y contenido. Null si falta.
        byte[] Whole()
        {
            if (half.Length < 4) return null; int n = 4 + (half[1] << 16 | half[2] << 8 | half[3]); if (n > 1 << 18) throw new IOException("Mensaje demasiado largo en la conexión segura");
            if (half.Length < n) return null; byte[] m = Part(half, 0, n); half = Part(half, n, half.Length - n); return m;
        }
        void Keep() { half = Join(half, Part(incoming, at, end - at)); at = end; }

        byte[] Expect(byte what, MemoryStream all)
        {
            byte[] m; while ((m = Whole()) == null) { Next(); if (kind != Handshake) throw new IOException("Respuesta no válida en la conexión segura"); Keep(); }
            if (m[0] != what) throw new IOException("Respuesta no esperada en la conexión segura (" + m[0] + ")");
            all.Write(m, 0, m.Length); return m;
        }
        // Al cambiar de claves no puede quedar nada de antes.
        void Fresh() { if (half.Length > 0) throw new IOException("Respuesta no válida en la conexión segura"); }

        // ------------------------------------------------------------ saludo

        /// <summary>
        /// Se presenta a host y comprueba que es el. check decide si vale su certificado, igual que en la conexion segura de Windows.
        /// Lanza IOException si algo no cuadra; quien llama cierra net.
        /// </summary>
        public Tls(Stream net, string host, RemoteCertificateValidationCallback check)
        {
            this.net = net; byte[] secret = Curve25519.NewPrivate(); IPAddress ip; var all = new MemoryStream();
            byte[] name = IPAddress.TryParse(host, out ip) ? none : Extension(0, Sized(2, new byte[] { 0 }, Sized(2, Encoding.ASCII.GetBytes(host))));
            byte[] hello = Join(new byte[] { 1 }, Sized(3, Short(0x0303), Crypto.Random(32), Sized(1, Crypto.Random(32)), Sized(2, Short(0x1303)), Sized(1, new byte[1]), Sized(2, name,
                Extension(10, Sized(2, Short(0x1D))), Extension(13, Sized(2, Short(0x0403, 0x0804, 0x0503, 0x0805, 0x0806, 0x0401))),
                Extension(43, Sized(1, Short(0x0304))), Extension(51, Sized(2, Short(0x1D), Sized(2, Curve25519.Public(secret)))))));
            all.Write(hello, 0, hello.Length); Say(Handshake, hello);

            byte[] m = Expect(ServerHello, all), share = null; var c = new Cursor(m, 4, m.Length); int version = 0;
            c.Take(34); c.Sized(1); int cipher = c.Number(2); c.Number(1);
            for (Cursor e = c.Sized(2); e.More; ) { int what = e.Number(2); Cursor v = e.Sized(2); if (what == 43) version = v.Number(2); else if (what == 51 && v.Number(2) == 0x1D) share = v.More ? v.Sized(2).Rest() : null; }
            byte[] shared = share != null && share.Length == 32 && version == 0x0304 && cipher == 0x1303 ? Curve25519.Shared(secret, share) : null;
            if (shared == null) throw new IOException("no admite esta manera de cifrar"); Fresh();

            byte[] empty = Crypto.Sha256(none), zero = new byte[32], hash = Crypto.Sha256(all.ToArray());
            byte[] stage = Crypto.Hmac(Expand(Crypto.Hmac(zero, zero), "derived", empty, 32), shared);
            var mine = new Way(Expand(stage, "c hs traffic", hash, 32)); receive = new Way(Expand(stage, "s hs traffic", hash, 32));
            Expect(Extensions, all);
            m = Expect(Certificates, all); c = new Cursor(m, 4, m.Length); c.Sized(1); var chain = new List<byte[]>();
            for (Cursor l = c.Sized(3); l.More; ) { chain.Add(l.Sized(3).Rest()); l.Sized(2); }
            hash = Crypto.Sha256(all.ToArray()); m = Expect(Verify, all); c = new Cursor(m, 4, m.Length);
            Identify(chain, host, check, c.Number(2), c.Sized(2).Rest(), Join(Encoding.ASCII.GetBytes(new string(' ', 64) + "TLS 1.3, server CertificateVerify"), new byte[1], hash));
            hash = Crypto.Sha256(all.ToArray()); m = Expect(Finished, all);
            if (!Util.Equal(Part(m, 4, m.Length - 4), receive.Proof(hash))) throw new IOException("Alguien ha tocado la conexión segura"); Fresh();

            hash = Crypto.Sha256(all.ToArray()); stage = Crypto.Hmac(Expand(stage, "derived", empty, 32), zero);
            Say(Change, new byte[] { 1 }); send = mine; Say(Handshake, Join(new byte[] { Finished }, Sized(3, mine.Proof(hash))));
            send = new Way(Expand(stage, "c ap traffic", hash, 32)); receive = new Way(Expand(stage, "s ap traffic", hash, 32)); greeting = false;
        }

        // Es quien dice ser: tiene la clave de su certificado, y Windows se fia de el para ese nombre.
        void Identify(List<byte[]> given, string host, RemoteCertificateValidationCallback check, int how, byte[] signature, byte[] said)
        {
            if (given.Count == 0) throw new IOException("no ha dado ningún certificado");
            try
            {
                var own = new X509Certificate2(given[0]);
                if (!Signed(own, how, signature, said)) throw new IOException("no tiene la clave de su certificado");
                using (var chain = new X509Chain())
                {
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // para servidores
                    for (int i = 1; i < given.Count; i++) try { chain.ChainPolicy.ExtraStore.Add(new X509Certificate2(given[i])); } catch (CryptographicException) { } // el que Windows no entiende
                    SslPolicyErrors wrong = chain.Build(own) ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors; uint why = Policy(chain, host);
                    if (why == 0x800B010F) wrong |= SslPolicyErrors.RemoteCertificateNameMismatch; else if (why != 0) wrong |= SslPolicyErrors.RemoteCertificateChainErrors;
                    if (!check(this, own, chain, wrong)) throw new IOException("su certificado no vale (" + wrong + ")");
                }
            }
            catch (CryptographicException e) { throw new IOException("su certificado no se entiende: " + e.Message); }
        }

        static bool Signed(X509Certificate2 own, int how, byte[] signature, byte[] said)
        {
            HashAlgorithmName hash = how == 0x0403 || how == 0x0804 ? HashAlgorithmName.SHA256 : how == 0x0503 || how == 0x0805 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA512;
            if (how == 0x0804 || how == 0x0805 || how == 0x0806) using (RSA r = own.GetRSAPublicKey()) return r != null && r.VerifyData(said, signature, hash, RSASignaturePadding.Pss);
            if (how != 0x0403 && how != 0x0503) return false;
            int size = how == 0x0403 ? 32 : 48; byte[] both = new byte[2 * size];
            // Dos numeros, cada uno con su longitud y quizas con un cero delante.
            var c = new Cursor(signature, 0, signature.Length); if (c.Number(1) != 0x30) return false; c = c.Sized(1);
            for (int i = 1; i <= 2; i++)
            {
                if (c.Number(1) != 2) return false; byte[] v = c.Sized(1).Rest(); int skip = 0; while (skip < v.Length && v[skip] == 0) skip++;
                if (v.Length - skip > size) return false; Buffer.BlockCopy(v, skip, both, i * size - (v.Length - skip), v.Length - skip);
            }
            using (ECDsa e = own.GetECDsaPublicKey()) return e != null && e.KeySize == 8 * size && e.VerifyData(said, both, hash);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SslPara { public int Size, Side, Checks; [MarshalAs(UnmanagedType.LPWStr)] public string Name; }
        [StructLayout(LayoutKind.Sequential)] struct PolicyPara { public int Size, Flags; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] struct PolicyStatus { public int Size; public uint Error; public int Chain, Element; public IntPtr Extra; }
        [DllImport("crypt32.dll", SetLastError = true)] static extern bool CertVerifyCertificateChainPolicy(IntPtr policy, IntPtr chain, ref PolicyPara para, ref PolicyStatus status);

        // Lo que dice Windows de ese certificado para ese nombre: 0 si vale.
        static uint Policy(X509Chain chain, string host)
        {
            var ssl = new SslPara { Side = 2, Name = host }; ssl.Size = Marshal.SizeOf(ssl); IntPtr p = Marshal.AllocHGlobal(ssl.Size);
            try
            {
                Marshal.StructureToPtr(ssl, p, false); var para = new PolicyPara { Extra = p }; para.Size = Marshal.SizeOf(para); var status = new PolicyStatus(); status.Size = Marshal.SizeOf(status);
                bool ok = CertVerifyCertificateChainPolicy((IntPtr)4, chain.ChainContext, ref para, ref status); Marshal.DestroyStructure(p, typeof(SslPara));
                return ok ? status.Error : 1;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        // ------------------------------------------------------------ datos

        /// <summary>Cambia las claves de los dos sentidos. Solo para pruebas: el otro tambien puede pedirlo.</summary>
        internal void Renew() { lock (outgoing) { Say(Handshake, new byte[] { Update, 0, 0, 1, 1 }); send.Next(); } }

        public override int Read(byte[] b, int offset, int count)
        {
            if (count == 0) return 0;
            while (at == end)
            {
                try { Next(); } catch (EndOfStreamException) { return 0; }
                if (kind == Content) continue; // puede venir vacio
                if (kind != Handshake) throw new IOException("Registro no válido en la conexión segura");
                Keep();
                for (byte[] m; (m = Whole()) != null; )
                {
                    if (m[0] == Ticket) continue; // para volver mas deprisa: no se usa
                    if (m[0] != Update || m.Length != 5 || m[4] > 1) throw new IOException("Mensaje no esperado en la conexión segura (" + m[0] + ")");
                    Fresh(); receive.Next(); if (m[4] == 1) lock (outgoing) { Say(Handshake, new byte[] { Update, 0, 0, 1, 0 }); send.Next(); }
                }
            }
            int n = Math.Min(count, end - at); Buffer.BlockCopy(incoming, at, b, offset, n); at += n;
            return n;
        }

        public override void Write(byte[] b, int offset, int count)
        {
            lock (outgoing) for (int n; count > 0; offset += n, count -= n) { n = Math.Min(count, MaxPlain); Buffer.BlockCopy(b, offset, outgoing, Head, n); Put(Content, n); }
        }

        protected override void Dispose(bool all) { if (all) net.Dispose(); base.Dispose(all); }
        public override void Flush() { }
        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override long Seek(long o, SeekOrigin from) { throw new NotSupportedException(); }
        public override void SetLength(long n) { throw new NotSupportedException(); }
    }
}
