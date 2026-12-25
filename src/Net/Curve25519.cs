// Curva 25519 (RFC 7748): con ella dos equipos acuerdan una clave secreta aunque alguien vea todo lo que se envian. Es la que
// usan Tailscale y WireGuard; Windows 10 no la da de forma aprovechable. El calculo no depende de la clave: ni saltos ni
// posiciones de memoria distintas segun sus bits.
using System;

namespace Puente.Net
{
    static unsafe class Curve25519
    {
        static readonly byte[] nine = Nine();
        static byte[] Nine() { var b = new byte[32]; b[0] = 9; return b; }

        public static byte[] NewPrivate() { byte[] k = Crypto.Random(32); Clamp(k); return k; }
        static void Clamp(byte[] k) { k[0] &= 248; k[31] = (byte)(k[31] & 127 | 64); }

        public static byte[] Public(byte[] secret) { return Multiply(secret, nine); }

        /// <summary>La clave comun; null si la del otro es una de las que darian siempre lo mismo.</summary>
        public static byte[] Shared(byte[] secret, byte[] other)
        {
            byte[] s = Multiply(secret, other); int any = 0;
            foreach (byte b in s) any |= b;
            return any == 0 ? null : s;
        }

        // Los numeros van en diez trozos de 26 y 25 bits, con signo, para que ningun producto se salga de 64.
        static byte[] Multiply(byte[] secret, byte[] point)
        {
            if (secret.Length != 32 || point.Length != 32) throw new ArgumentException("Clave de tamaño incorrecto");
            var e = (byte[])secret.Clone(); Clamp(e);
            long* m = stackalloc long[80];
            long* x1 = m, x2 = m + 10, z2 = m + 20, x3 = m + 30, z3 = m + 40, a = m + 50, b = m + 60, c = m + 70;
            Read(x1, point);
            for (int i = 0; i < 10; i++) { x2[i] = z2[i] = z3[i] = 0; x3[i] = x1[i]; }
            x2[0] = z3[0] = 1;
            int swap = 0;
            for (int at = 254; at >= 0; at--)
            {
                int bit = e[at >> 3] >> (at & 7) & 1;
                Swap(x2, x3, swap ^ bit); Swap(z2, z3, swap ^ bit); swap = bit;
                Sub(a, x3, z3); Sub(b, x2, z2); Add(x2, x2, z2); Add(z2, x3, z3);
                Mul(z3, a, x2); Mul(z2, z2, b); Mul(a, b, b); Mul(b, x2, x2);
                Add(x3, z3, z2); Sub(z2, z3, z2); Mul(x2, b, a); Sub(b, b, a);
                Mul(z2, z2, z2);
                for (int i = 0; i < 10; i++) c[i] = b[i] * 121666;
                Carry(z3, c);
                Mul(x3, x3, x3); Add(a, a, z3); Mul(z3, x1, z2); Mul(z2, b, a);
            }
            Swap(x2, x3, swap); Swap(z2, z3, swap);
            Invert(a, z2); Mul(x2, x2, a);
            Array.Clear(e, 0, 32);
            byte[] r = Write(x2);
            for (int i = 0; i < 80; i++) m[i] = 0;
            return r;
        }

        static int At(int limb) { return (limb * 51 + 1) >> 1; } // primer bit de cada trozo

        static void Read(long* f, byte[] b)
        {
            for (int i = 0; i < 10; i++)
            {
                int at = At(i), n = At(i + 1) - at; ulong v = 0;
                for (int k = 0; k < 5 && (at >> 3) + k < 32; k++) v |= (ulong)b[(at >> 3) + k] << 8 * k;
                f[i] = (long)(v >> (at & 7) & (1UL << n) - 1);
            }
        }

        static byte[] Write(long* f)
        {
            long* h = stackalloc long[10];
            for (int i = 0; i < 10; i++) h[i] = f[i];
            // Cuantas veces cabe el modulo: 0 o 1. Se resta, y queda el unico valor entre 0 y el.
            long q = 19 * h[9] + (1 << 24) >> 25;
            for (int i = 0; i < 10; i++) q = h[i] + q >> 26 - (i & 1);
            h[0] += 19 * q;
            for (int i = 0; i < 10; i++) { int n = 26 - (i & 1); long c = h[i] >> n; h[i] -= c << n; if (i < 9) h[i + 1] += c; }
            var b = new byte[32];
            for (int i = 0; i < 10; i++)
            {
                int at = At(i); ulong v = (ulong)h[i] << (at & 7);
                for (int k = at >> 3; v != 0 && k < 32; k++) { b[k] |= (byte)v; v >>= 8; }
            }
            return b;
        }

        static void Add(long* h, long* f, long* g) { for (int i = 0; i < 10; i++) h[i] = f[i] + g[i]; }
        static void Sub(long* h, long* f, long* g) { for (int i = 0; i < 10; i++) h[i] = f[i] - g[i]; }
        static void Swap(long* f, long* g, int yes) { long mask = -yes; for (int i = 0; i < 10; i++) { long x = mask & (f[i] ^ g[i]); f[i] ^= x; g[i] ^= x; } }

        static void Mul(long* h, long* f, long* g)
        {
            long* t = stackalloc long[20]; long* r = stackalloc long[10];
            for (int i = 0; i < 10; i++) { t[i] = 19 * g[i]; t[10 + i] = g[i]; } // lo que se sale por arriba vuelve multiplicado por 19
            long f0 = f[0], f1 = f[1], f2 = f[2], f3 = f[3], f4 = f[4], f5 = f[5], f6 = f[6], f7 = f[7], f8 = f[8], f9 = f[9];
            for (int k = 0; k < 10; k++)
            {
                long* p = t + 10 + k;
                r[k] = f0 * p[0] + f2 * p[-2] + f4 * p[-4] + f6 * p[-6] + f8 * p[-8] + (f1 * p[-1] + f3 * p[-3] + f5 * p[-5] + f7 * p[-7] + f9 * p[-9] << 1 - (k & 1));
            }
            Carry(h, r);
        }

        static void Carry(long* h, long* r)
        {
            long c;
            for (int i = 0; i < 9; i++) { int n = 26 - (i & 1); c = r[i] + (1L << n - 1) >> n; h[i] = r[i] - (c << n); r[i + 1] += c; }
            c = r[9] + (1 << 24) >> 25; h[9] = r[9] - (c << 25); h[0] += 19 * c;
            c = h[0] + (1 << 25) >> 26; h[0] -= c << 26; h[1] += c;
        }

        // z elevado a 2^255 - 21.
        static void Invert(long* r, long* z)
        {
            long* m = stackalloc long[50];
            long* a = m, b = m + 10, c = m + 20, d = m + 30, t = m + 40;
            Mul(a, z, z); Square(b, a, 2); Mul(b, z, b); Mul(a, a, b); Mul(c, a, a); Mul(b, b, c);
            Square(c, b, 5); Mul(b, c, b); Square(c, b, 10); Mul(c, c, b); Square(d, c, 20); Mul(c, d, c);
            Square(c, c, 10); Mul(b, c, b); Square(c, b, 50); Mul(c, c, b); Square(d, c, 100); Mul(c, d, c);
            Square(c, c, 50); Mul(b, c, b); Square(b, b, 5); Mul(r, b, a);
        }
        static void Square(long* r, long* f, int times) { Mul(r, f, f); for (int i = 1; i < times; i++) Mul(r, r, r); }
    }
}
