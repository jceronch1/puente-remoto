// Cifrado con autenticacion ChaCha20-Poly1305 (RFC 8439), con el que protegen los datos WireGuard y el canal de Tailscale, y
// la caja de NaCl (XSalsa20-Poly1305), con la que se presentan los equipos entre si. Windows 10 no trae ninguno de los dos.
// Quien lo usa cifra y descifra en el mismo sitio, sin reservar memoria: por aqui pasa todo lo que se envia.
using System;

namespace Puente.Net
{
    static unsafe class ChaCha
    {
        public const int TagSize = 16;

        // ------------------------------------------------------------ ChaCha20-Poly1305

        /// <summary>
        /// Cifra n bytes de b y pone detras los 16 de la firma. nonce son los ultimos 8 bytes del numero de un solo uso, leidos del
        /// primero al ultimo, y first, los 4 primeros. extra se firma pero no se envia.
        /// </summary>
        public static void Seal(byte[] key, ulong nonce, byte[] extra, byte[] b, int at, int n, uint first = 0)
        {
            if (key.Length != 32 || at < 0 || n < 0 || at + n + TagSize > b.Length) throw new ArgumentException("No cabe");
            uint* s = stackalloc uint[16]; uint* one = stackalloc uint[16];
            Start(s, key, nonce); s[13] = first; Block(s, one); s[12] = 1;
            fixed (byte* p = b) { Stream(s, p + at, n); Sign(one, extra, p + at, n, p + at + n); }
        }

        /// <summary>Descifra: n cuenta tambien la firma. Falso, sin tocar nada, si no es autentico.</summary>
        public static bool Open(byte[] key, ulong nonce, byte[] extra, byte[] b, int at, int n, uint first = 0)
        {
            if (n < TagSize || key.Length != 32 || at < 0 || at + n > b.Length) return false;
            uint* s = stackalloc uint[16]; uint* one = stackalloc uint[16]; byte* tag = stackalloc byte[16];
            Start(s, key, nonce); s[13] = first; Block(s, one); s[12] = 1; n -= TagSize;
            fixed (byte* p = b)
            {
                Sign(one, extra, p + at, n, tag);
                if (!Same(tag, p + at + n)) return false;
                Stream(s, p + at, n);
            }
            return true;
        }

        static bool Same(byte* a, byte* b) { int d = 0; for (int i = 0; i < 16; i++) d |= a[i] ^ b[i]; return d == 0; }

        static void Sign(uint* key, byte[] extra, byte* data, int n, byte* tag)
        {
            var m = new Poly(key); byte* rest = stackalloc byte[16];
            int e = extra == null ? 0 : extra.Length;
            if (e > 0) fixed (byte* p = extra) m.Padded(p, e, rest);
            m.Padded(data, n, rest);
            ((ulong*)rest)[0] = (ulong)e; ((ulong*)rest)[1] = (ulong)n;
            m.Blocks(rest, 16, 1 << 24); m.End(tag);
        }

        static void Start(uint* s, byte[] key, ulong nonce)
        {
            s[0] = 0x61707865; s[1] = 0x3320646E; s[2] = 0x79622D32; s[3] = 0x6B206574;
            fixed (byte* k = key) for (int i = 0; i < 8; i++) s[4 + i] = ((uint*)k)[i];
            s[12] = s[13] = 0; s[14] = (uint)nonce; s[15] = (uint)(nonce >> 32);
        }

        static void Stream(uint* s, byte* p, int n)
        {
            uint* k = stackalloc uint[16];
            for (; n >= 64; n -= 64, p += 64)
            {
                Block(s, k); s[12]++;
                for (int i = 0; i < 8; i++) ((ulong*)p)[i] ^= ((ulong*)k)[i];
            }
            if (n == 0) return;
            Block(s, k); s[12]++;
            for (int i = 0; i < n; i++) p[i] ^= ((byte*)k)[i];
        }

        static void Block(uint* s, uint* o)
        {
            Rounds(s, o);
            for (int i = 0; i < 16; i++) o[i] += s[i];
        }

        static void Rounds(uint* s, uint* o)
        {
            uint a = s[0], b = s[1], c = s[2], d = s[3], e = s[4], f = s[5], g = s[6], h = s[7], i = s[8], j = s[9], k = s[10], l = s[11], m = s[12], n = s[13], q = s[14], r = s[15];
            for (int t = 0; t < 10; t++)
            {
                a += e; m ^= a; m = m << 16 | m >> 16; i += m; e ^= i; e = e << 12 | e >> 20; a += e; m ^= a; m = m << 8 | m >> 24; i += m; e ^= i; e = e << 7 | e >> 25;
                b += f; n ^= b; n = n << 16 | n >> 16; j += n; f ^= j; f = f << 12 | f >> 20; b += f; n ^= b; n = n << 8 | n >> 24; j += n; f ^= j; f = f << 7 | f >> 25;
                c += g; q ^= c; q = q << 16 | q >> 16; k += q; g ^= k; g = g << 12 | g >> 20; c += g; q ^= c; q = q << 8 | q >> 24; k += q; g ^= k; g = g << 7 | g >> 25;
                d += h; r ^= d; r = r << 16 | r >> 16; l += r; h ^= l; h = h << 12 | h >> 20; d += h; r ^= d; r = r << 8 | r >> 24; l += r; h ^= l; h = h << 7 | h >> 25;
                a += f; r ^= a; r = r << 16 | r >> 16; k += r; f ^= k; f = f << 12 | f >> 20; a += f; r ^= a; r = r << 8 | r >> 24; k += r; f ^= k; f = f << 7 | f >> 25;
                b += g; m ^= b; m = m << 16 | m >> 16; l += m; g ^= l; g = g << 12 | g >> 20; b += g; m ^= b; m = m << 8 | m >> 24; l += m; g ^= l; g = g << 7 | g >> 25;
                c += h; n ^= c; n = n << 16 | n >> 16; i += n; h ^= i; h = h << 12 | h >> 20; c += h; n ^= c; n = n << 8 | n >> 24; i += n; h ^= i; h = h << 7 | h >> 25;
                d += e; q ^= d; q = q << 16 | q >> 16; j += q; e ^= j; e = e << 12 | e >> 20; d += e; q ^= d; q = q << 8 | q >> 24; j += q; e ^= j; e = e << 7 | e >> 25;
            }
            o[0] = a; o[1] = b; o[2] = c; o[3] = d; o[4] = e; o[5] = f; o[6] = g; o[7] = h; o[8] = i; o[9] = j; o[10] = k; o[11] = l; o[12] = m; o[13] = n; o[14] = q; o[15] = r;
        }

        /// <summary>Lo mismo con un numero de un solo uso de 24 bytes (XChaCha20).</summary>
        public static bool OpenLong(byte[] key, byte[] nonce, byte[] extra, byte[] b, int at, int n) { return Open(Sub(key, nonce), BitConverter.ToUInt64(nonce, 16), extra, b, at, n); }
        public static void SealLong(byte[] key, byte[] nonce, byte[] extra, byte[] b, int at, int n) { Seal(Sub(key, nonce), BitConverter.ToUInt64(nonce, 16), extra, b, at, n); }
        static byte[] Sub(byte[] key, byte[] nonce)
        {
            uint* s = stackalloc uint[16]; uint* o = stackalloc uint[16]; var r = new byte[32];
            Start(s, key, 0);
            for (int i = 0; i < 4; i++) s[12 + i] = BitConverter.ToUInt32(nonce, 4 * i);
            Rounds(s, o);
            for (int i = 0; i < 16; i++) { r[i] = ((byte*)o)[i]; r[16 + i] = ((byte*)(o + 12))[i]; }
            return r;
        }

        // ------------------------------------------------------------ Poly1305

        // Una suma de control que solo puede calcular quien tiene la clave de un solo uso. Numeros en cinco trozos de 26 bits.
        struct Poly
        {
            readonly ulong r0, r1, r2, r3, r4; ulong h0, h1, h2, h3, h4; readonly uint s0, s1, s2, s3;
            public Poly(uint* k)
            {
                r0 = k[0] & 0x3FFFFFF; r1 = (k[0] >> 26 | k[1] << 6) & 0x3FFFF03; r2 = (k[1] >> 20 | k[2] << 12) & 0x3FFC0FF; r3 = (k[2] >> 14 | k[3] << 18) & 0x3F03FFF; r4 = k[3] >> 8 & 0x00FFFFF;
                h0 = h1 = h2 = h3 = h4 = 0; s0 = k[4]; s1 = k[5]; s2 = k[6]; s3 = k[7];
            }

            /// <summary>Lo que no llena el ultimo bloque se completa con ceros.</summary>
            public void Padded(byte* p, int n, byte* rest)
            {
                int whole = n & ~15; Blocks(p, whole, 1 << 24);
                if (whole == n) return;
                for (int i = 0; i < 16; i++) rest[i] = whole + i < n ? p[whole + i] : (byte)0;
                Blocks(rest, 16, 1 << 24);
            }

            /// <summary>El ultimo, si no esta entero, acaba en un 1.</summary>
            public void Last(byte* p, int n, byte* rest)
            {
                int whole = n & ~15; Blocks(p, whole, 1 << 24);
                if (whole == n) return;
                for (int i = 0; i < 16; i++) rest[i] = whole + i < n ? p[whole + i] : whole + i == n ? (byte)1 : (byte)0;
                Blocks(rest, 16, 0);
            }

            public void Blocks(byte* p, int n, uint top)
            {
                const ulong M = 0x3FFFFFF;
                ulong a = h0, b = h1, c = h2, d = h3, e = h4, s1 = r1 * 5, s2 = r2 * 5, s3 = r3 * 5, s4 = r4 * 5;
                for (; n >= 16; n -= 16, p += 16)
                {
                    uint* w = (uint*)p;
                    a += w[0] & M; b += (w[0] >> 26 | w[1] << 6) & M; c += (w[1] >> 20 | w[2] << 12) & M; d += (w[2] >> 14 | w[3] << 18) & M; e += w[3] >> 8 | top;
                    ulong x0 = a * r0 + b * s4 + c * s3 + d * s2 + e * s1;
                    ulong x1 = a * r1 + b * r0 + c * s4 + d * s3 + e * s2 + (x0 >> 26);
                    ulong x2 = a * r2 + b * r1 + c * r0 + d * s4 + e * s3 + (x1 >> 26);
                    ulong x3 = a * r3 + b * r2 + c * r1 + d * r0 + e * s4 + (x2 >> 26);
                    ulong x4 = a * r4 + b * r3 + c * r2 + d * r1 + e * r0 + (x3 >> 26);
                    a = (x0 & M) + (x4 >> 26) * 5; b = (x1 & M) + (a >> 26); a &= M; c = x2 & M; d = x3 & M; e = x4 & M;
                }
                h0 = a; h1 = b; h2 = c; h3 = d; h4 = e;
            }

            public void End(byte* tag)
            {
                const ulong M = 0x3FFFFFF;
                h2 += h1 >> 26; h1 &= M; h3 += h2 >> 26; h2 &= M; h4 += h3 >> 26; h3 &= M; h0 += (h4 >> 26) * 5; h4 &= M; h1 += h0 >> 26; h0 &= M;
                ulong g0 = h0 + 5, g1 = h1 + (g0 >> 26), g2 = h2 + (g1 >> 26), g3 = h3 + (g2 >> 26), g4 = h4 + (g3 >> 26);
                ulong over = 0 - (g4 >> 26), under = ~over; // si pasa del modulo, se resta
                g0 &= M; g1 &= M; g2 &= M; g3 &= M; g4 &= M;
                ulong a = h0 & under | g0 & over, b = h1 & under | g1 & over, c = h2 & under | g2 & over, d = h3 & under | g3 & over, e = h4 & under | g4 & over;
                ulong f = ((a | b << 26) & 0xFFFFFFFF) + s0; ((uint*)tag)[0] = (uint)f;
                f = ((b >> 6 | c << 20) & 0xFFFFFFFF) + s1 + (f >> 32); ((uint*)tag)[1] = (uint)f;
                f = ((c >> 12 | d << 14) & 0xFFFFFFFF) + s2 + (f >> 32); ((uint*)tag)[2] = (uint)f;
                f = ((d >> 18 | e << 8) & 0xFFFFFFFF) + s3 + (f >> 32); ((uint*)tag)[3] = (uint)f;
            }
        }

        // ------------------------------------------------------------ caja de NaCl

        /// <summary>Clave comun de dos equipos para sus cajas; null si la publica no vale.</summary>
        public static byte[] BoxKey(byte[] secret, byte[] other)
        {
            byte[] s = Curve25519.Shared(secret, other);
            return s == null ? null : SalsaSub(s, new byte[16]);
        }

        /// <summary>Numero de un solo uso (24), firma (16) y contenido cifrado.</summary>
        public static byte[] Box(byte[] key, byte[] data, int n)
        {
            byte[] nonce = Crypto.Random(24); var r = new byte[40 + n];
            Buffer.BlockCopy(nonce, 0, r, 0, 24); Buffer.BlockCopy(data, 0, r, 40, n);
            uint* s = stackalloc uint[16]; uint* k = stackalloc uint[16]; byte* rest = stackalloc byte[16];
            SalsaStart(s, SalsaSub(key, nonce), nonce); SalsaBlock(s, k);
            fixed (byte* p = r) { Salsa(s, k, p + 40, n); var m = new Poly(k); m.Last(p + 40, n, rest); m.End(p + 24); }
            return r;
        }

        /// <summary>Abre una caja de n bytes; null si no es autentica.</summary>
        public static byte[] Unbox(byte[] key, byte[] b, int at, int n)
        {
            if (n < 40 || at < 0 || at + n > b.Length) return null;
            var nonce = new byte[24]; Buffer.BlockCopy(b, at, nonce, 0, 24);
            uint* s = stackalloc uint[16]; uint* k = stackalloc uint[16]; byte* rest = stackalloc byte[16], tag = stackalloc byte[16];
            SalsaStart(s, SalsaSub(key, nonce), nonce); SalsaBlock(s, k); n -= 40;
            fixed (byte* p = b) { var m = new Poly(k); m.Last(p + at + 40, n, rest); m.End(tag); if (!Same(tag, p + at + 24)) return null; }
            var r = new byte[n]; Buffer.BlockCopy(b, at + 40, r, 0, n);
            if (n > 0) fixed (byte* p = r) Salsa(s, k, p, n);
            return r;
        }

        // Los 32 primeros bytes del flujo son la clave de la firma; con el resto se cifra.
        static void Salsa(uint* s, uint* first, byte* p, int n)
        {
            uint* k = stackalloc uint[16];
            for (int i = 0; i < 16; i++) k[i] = first[i];
            for (int i = 0, at = 32; i < n; i++, at++)
            {
                if (at == 64) { s[8]++; SalsaBlock(s, k); at = 0; }
                p[i] ^= ((byte*)k)[at];
            }
        }

        static void SalsaStart(uint* s, byte[] key, byte[] nonce)
        {
            s[0] = 0x61707865; s[5] = 0x3320646E; s[10] = 0x79622D32; s[15] = 0x6B206574;
            for (int i = 0; i < 4; i++) { s[1 + i] = BitConverter.ToUInt32(key, 4 * i); s[11 + i] = BitConverter.ToUInt32(key, 16 + 4 * i); }
            s[6] = BitConverter.ToUInt32(nonce, 16); s[7] = BitConverter.ToUInt32(nonce, 20); s[8] = s[9] = 0;
        }

        static void SalsaBlock(uint* s, uint* o) { SalsaRounds(s, o); for (int i = 0; i < 16; i++) o[i] += s[i]; }

        static void SalsaRounds(uint* s, uint* x)
        {
            for (int i = 0; i < 16; i++) x[i] = s[i];
            for (int t = 0; t < 10; t++)
            {
                Q(x, 0, 4, 8, 12); Q(x, 5, 9, 13, 1); Q(x, 10, 14, 2, 6); Q(x, 15, 3, 7, 11);
                Q(x, 0, 1, 2, 3); Q(x, 5, 6, 7, 4); Q(x, 10, 11, 8, 9); Q(x, 15, 12, 13, 14);
            }
        }
        static void Q(uint* x, int a, int b, int c, int d)
        {
            uint v = x[a] + x[d]; x[b] ^= v << 7 | v >> 25; v = x[b] + x[a]; x[c] ^= v << 9 | v >> 23;
            v = x[c] + x[b]; x[d] ^= v << 13 | v >> 19; v = x[d] + x[c]; x[a] ^= v << 18 | v >> 14;
        }

        static byte[] SalsaSub(byte[] key, byte[] nonce)
        {
            uint* s = stackalloc uint[16]; uint* o = stackalloc uint[16]; var r = new byte[32];
            var n = new byte[24]; SalsaStart(s, key, n);
            for (int i = 0; i < 4; i++) s[6 + i] = BitConverter.ToUInt32(nonce, 4 * i);
            SalsaRounds(s, o);
            int[] from = { 0, 5, 10, 15, 6, 7, 8, 9 };
            for (int i = 0; i < 8; i++) Buffer.BlockCopy(BitConverter.GetBytes(o[from[i]]), 0, r, 4 * i, 4);
            return r;
        }
    }
}
