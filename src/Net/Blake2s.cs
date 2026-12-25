// Resumen BLAKE2s (RFC 7693), y las claves que se derivan con el. Lo usan WireGuard y el canal de Tailscale.
using System;

namespace Puente.Net
{
    sealed class Blake2s
    {
        static readonly uint[] start = { 0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19 };
        static readonly byte[] order =
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
            14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3,
            11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4,
            7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8,
            9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13,
            2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9,
            12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11,
            13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10,
            6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5,
            10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0,
        };

        readonly uint[] h = (uint[])start.Clone(), m = new uint[16], v = new uint[16];
        readonly byte[] block = new byte[64]; readonly int size; int used; ulong total;

        /// <summary>size: bytes del resultado, hasta 32. Con key, solo quien la tiene puede calcularlo.</summary>
        public Blake2s(int size, byte[] key = null)
        {
            this.size = size;
            h[0] ^= 0x01010000 ^ (uint)(key == null ? 0 : key.Length) << 8 ^ (uint)size;
            if (key != null) { Buffer.BlockCopy(key, 0, block, 0, key.Length); used = 64; }
        }

        public Blake2s Add(byte[] b, int at, int n)
        {
            while (n > 0)
            {
                if (used == 64) { total += 64; Mix(false); used = 0; } // el ultimo se guarda: se trata distinto
                int c = Math.Min(n, 64 - used); Buffer.BlockCopy(b, at, block, used, c); used += c; at += c; n -= c;
            }
            return this;
        }
        public Blake2s Add(byte[] b) { return Add(b, 0, b.Length); }

        public byte[] End()
        {
            total += (ulong)used; Array.Clear(block, used, 64 - used); Mix(true);
            var r = new byte[size]; for (int i = 0; i < size; i++) r[i] = (byte)(h[i >> 2] >> 8 * (i & 3));
            return r;
        }

        void Mix(bool last)
        {
            Buffer.BlockCopy(block, 0, m, 0, 64);
            Array.Copy(h, 0, v, 0, 8); Array.Copy(start, 0, v, 8, 8);
            v[12] ^= (uint)total; v[13] ^= (uint)(total >> 32); if (last) v[14] = ~v[14];
            for (int i = 0; i < 160; i += 16)
            {
                G(0, 4, 8, 12, i); G(1, 5, 9, 13, i + 2); G(2, 6, 10, 14, i + 4); G(3, 7, 11, 15, i + 6);
                G(0, 5, 10, 15, i + 8); G(1, 6, 11, 12, i + 10); G(2, 7, 8, 13, i + 12); G(3, 4, 9, 14, i + 14);
            }
            for (int i = 0; i < 8; i++) h[i] ^= v[i] ^ v[i + 8];
        }

        void G(int a, int b, int c, int d, int i)
        {
            uint x = v[a], y = v[b], z = v[c], w = v[d];
            x += y + m[order[i]]; w ^= x; w = w >> 16 | w << 16; z += w; y ^= z; y = y >> 12 | y << 20;
            x += y + m[order[i + 1]]; w ^= x; w = w >> 8 | w << 24; z += w; y ^= z; y = y >> 7 | y << 25;
            v[a] = x; v[b] = y; v[c] = z; v[d] = w;
        }

        // ------------------------------------------------------------ usos

        public static byte[] Hash(params byte[][] parts) { var b = new Blake2s(32); foreach (byte[] p in parts) b.Add(p); return b.End(); }

        static byte[] Hmac(byte[] key, byte[] one, byte[] two)
        {
            var inner = new byte[64]; var outer = new byte[64];
            Buffer.BlockCopy(key, 0, inner, 0, key.Length); Buffer.BlockCopy(key, 0, outer, 0, key.Length);
            for (int i = 0; i < 64; i++) { inner[i] ^= 0x36; outer[i] ^= 0x5C; }
            return Hash(outer, Hash(inner, one, two));
        }

        static readonly byte[] none = new byte[0];
        /// <summary>HKDF: de una clave en curso y algo nuevo salen n claves de 32 bytes.</summary>
        public static byte[][] Derive(byte[] chain, byte[] input, int n)
        {
            byte[] secret = Hmac(chain, input, none), last = none; var r = new byte[n][];
            for (int i = 0; i < n; i++) r[i] = last = Hmac(secret, last, new[] { (byte)(i + 1) });
            return r;
        }
    }
}
