// El cifrado de Tailscale y de WireGuard que lleva Puente: casos publicados en las normas y, si se da un archivo, otros al azar
// calculados con las bibliotecas oficiales.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Puente.Net;

namespace Puente.Pruebas
{
    static class PruebaCifrado
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        static byte[] H(string s) { s = s.Replace(" ", ""); if (s == "-") s = ""; var b = new byte[s.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(2 * i, 2), 16); return b; }
        static string S(byte[] b) { return b == null ? "null" : b.Length == 0 ? "-" : BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }

        static byte[] Seal(byte[] key, ulong nonce, byte[] extra, byte[] plain) { var b = new byte[plain.Length + 16]; plain.CopyTo(b, 0); ChaCha.Seal(key, nonce, extra, b, 0, plain.Length); return b; }

        public static void Run(string[] args)
        {
            Published();
            if (args.Length > 0) Official(args[0], args.Length > 1 ? args[1] : null);
            Speed();
        }

        static void Published()
        {
            Console.WriteLine("Cifrado: casos publicados");
            byte[] a = H("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4"), b = H("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
            Check("Curva 25519 (RFC 7748, 5.2 y 6.1)", S(Curve25519.Shared(a, H("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c"))) == "c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552"
                && S(Curve25519.Public(b)) == "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
            byte[] k = H("0900000000000000000000000000000000000000000000000000000000000000"), u = (byte[])k.Clone();
            for (int i = 0; i < 1000; i++) { byte[] r = Curve25519.Shared(k, u); u = k; k = r; }
            Check("Curva 25519, mil vueltas (RFC 7748, 5.2)", S(k) == "684cf59ba83309552800ef566f2f4d3c1c3887c49360e3875f2eb94d99532c51");
            Check("Una clave publica nula no vale", Curve25519.Shared(a, new byte[32]) == null);
            Check("BLAKE2s (RFC 7693)", S(Blake2s.Hash(Encoding.ASCII.GetBytes("abc"))) == "508c5e8c327c14e2e1a72ba34eeb452f37458b209ed63a294d999b4c86675982");
            byte[] key = Enumerable.Range(0x80, 32).Select(i => (byte)i).ToArray(), text = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
            // La norma usa un numero de un solo uso que no empieza por cero: aqui se comprueba con el de sus casos de la version larga.
            byte[] extra = H("50515253c0c1c2c3c4c5c6c7"), nonce = H("404142434445464748494a4b4c4d4e4f5051525354555657"), box = new byte[text.Length + 16];
            text.CopyTo(box, 0); ChaCha.SealLong(key, nonce, extra, box, 0, text.Length);
            Check("XChaCha20-Poly1305 (borrador de la norma, A.3.1)", S(box) == "bd6d179d3e83d43b9576579493c0e939572a1700252bfaccbed2902c21396cbb731c7f1b0b4aa6440bf3a82f4eda7e39ae64c6708c54c216cb96b72e1213b4522f8c9ba40db5d945b11b69b982c1bb9e3f3fac2bc369488f76b2383565d3fff921f9664c97637da9768812f615c68b13b52ec0875924c1c7987947deafd8780acf49");
            Check("y se abre", ChaCha.OpenLong(key, nonce, extra, box, 0, box.Length) && box.Take(text.Length).SequenceEqual(text));
            byte[] c = ChaCha.Box(ChaCha.BoxKey(a, Curve25519.Public(b)), text, text.Length);
            Check("Caja de NaCl, de ida y vuelta", S(ChaCha.Unbox(ChaCha.BoxKey(b, Curve25519.Public(a)), c, 0, c.Length)) == S(text));
            c[c.Length - 1] ^= 1; Check("Si se toca, no se abre", ChaCha.Unbox(ChaCha.BoxKey(b, Curve25519.Public(a)), c, 0, c.Length) == null);
            byte[] sealed1 = Seal(key, 7, null, text); int wrong = 0;
            for (int i = 0; i < sealed1.Length; i++) { var x = (byte[])sealed1.Clone(); x[i] ^= 16; if (ChaCha.Open(key, 7, null, x, 0, x.Length)) wrong++; }
            Check("Un bit cambiado en cualquier sitio se nota", wrong == 0 && ChaCha.Open(key, 7, null, (byte[])sealed1.Clone(), 0, sealed1.Length) && !ChaCha.Open(key, 8, null, sealed1, 0, sealed1.Length));
        }

        static void Official(string path, string give)
        {
            Console.WriteLine("Cifrado: casos calculados con las bibliotecas oficiales");
            var good = new Dictionary<string, int>(); var bad = new Dictionary<string, int>(); var boxes = new List<string>();
            foreach (string line in File.ReadLines(path))
            {
                string[] p = line.Split(' '); bool ok = false;
                switch (p[0])
                {
                    case "x25519": ok = S(Curve25519.Shared(H(p[1]), H(p[2]))) == p[3]; break;
                    case "blake": ok = S(Blake2s.Hash(H(p[1]))) == p[2]; break;
                    case "blakemac": ok = S(new Blake2s(16, H(p[1])).Add(H(p[2])).End()) == p[3]; break;
                    case "hkdf": ok = string.Concat(Blake2s.Derive(H(p[1]), H(p[2]), 3).Select(S)) == p[3]; break;
                    case "chapoly": byte[] s = Seal(H(p[1]), ulong.Parse(p[2]), H(p[3]), H(p[4])); ok = S(s) == p[5] && ChaCha.Open(H(p[1]), ulong.Parse(p[2]), H(p[3]), s, 0, s.Length) && S(s.Take(s.Length - 16).ToArray()) == p[4]; break;
                    case "xchapoly": byte[] t = H(p[4]), x = new byte[t.Length + 16]; t.CopyTo(x, 0); ChaCha.SealLong(H(p[1]), H(p[2]), H(p[3]), x, 0, t.Length); ok = S(x) == p[5]; break;
                    case "box":
                        byte[] key = ChaCha.BoxKey(H(p[1]), H(p[2])), b = H(p[5]);
                        ok = S(key) == p[3] && S(ChaCha.Unbox(key, b, 0, b.Length)) == p[4];
                        byte[] mine = Crypto.Random(1 + boxes.Count), other = Curve25519.NewPrivate();
                        boxes.Add(p[1] + " " + S(Curve25519.Public(other)) + " " + S(mine) + " " + S(ChaCha.Box(ChaCha.BoxKey(other, Curve25519.Public(H(p[1]))), mine, mine.Length)));
                        break;
                }
                Dictionary<string, int> d = ok ? good : bad; int n; d.TryGetValue(p[0], out n); d[p[0]] = n + 1;
            }
            foreach (string k in good.Keys.Union(bad.Keys)) Check(k + ": " + (good.ContainsKey(k) ? good[k] : 0) + " iguales", !bad.ContainsKey(k));
            if (give != null) File.WriteAllLines(give, boxes);
        }

        static void Speed()
        {
            byte[] key = Crypto.Random(32), b = new byte[1300], a = Curve25519.NewPrivate(), p = Curve25519.Public(Curve25519.NewPrivate());
            for (int i = 0; i < 3000; i++) ChaCha.Seal(key, 1, null, b, 0, 1200); // que se compile antes de medir
            double t = Clock.Ms; int n = 0; while (Clock.Ms - t < 700) { for (int i = 0; i < 100; i++) ChaCha.Seal(key, (ulong)n++, null, b, 0, 1200); }
            double rate = n * 1200.0 / 1048576 / ((Clock.Ms - t) / 1000);
            for (int i = 0; i < 20; i++) Curve25519.Shared(a, p);
            t = Clock.Ms; int m = 0; while (Clock.Ms - t < 300) { Curve25519.Shared(a, p); m++; }
            Console.WriteLine("  cifra {0:0} MB/s en paquetes de 1200 bytes; acuerda una clave en {1:0.00} ms", rate, (Clock.Ms - t) / m);
            Check("Cifra deprisa", rate > 60);
        }
    }
}
