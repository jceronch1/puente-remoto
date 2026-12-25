// Criptografia: solo primitivas de Windows (CNG). SRP usa la aritmetica de enteros grandes de .NET.
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Puente.Net
{
    public static class Crypto
    {
        static readonly RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();

        public static byte[] Random(int n) { var b = new byte[n]; rng.GetBytes(b); return b; }

        public static byte[] Sha256(params byte[][] parts)
        {
            using (var h = SHA256.Create())
            {
                foreach (byte[] p in parts) h.TransformBlock(p, 0, p.Length, null, 0);
                h.TransformFinalBlock(new byte[0], 0, 0);
                return h.Hash;
            }
        }

        public static byte[] Hmac(byte[] key, params byte[][] parts)
        {
            using (var h = new HMACSHA256(key))
            {
                foreach (byte[] p in parts) h.TransformBlock(p, 0, p.Length, null, 0);
                h.TransformFinalBlock(new byte[0], 0, 0);
                return h.Hash;
            }
        }

        /// <summary>HKDF-SHA256 (RFC 5869).</summary>
        public static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int length)
        {
            byte[] prk = Hmac(salt, ikm), t = new byte[0], okm = new byte[length];
            for (int done = 0, i = 1; done < length; i++)
            {
                t = Hmac(prk, t, info, new[] { (byte)i });
                int n = Math.Min(t.Length, length - done);
                Buffer.BlockCopy(t, 0, okm, done, n);
                done += n;
            }
            return okm;
        }
        public static byte[] Hkdf(byte[] ikm, byte[] salt, string info, int length) { return Hkdf(ikm, salt, Encoding.ASCII.GetBytes(info), length); }

        /// <summary>PBKDF2-HMAC-SHA256: encarece probar contrasenas.</summary>
        public static byte[] Pbkdf2(string password, byte[] salt, int iterations, int length)
        {
            IntPtr alg;
            Check(BCryptOpenAlgorithmProvider(out alg, "SHA256", null, 8 /* HMAC */));
            try
            {
                byte[] p = Encoding.UTF8.GetBytes(password), o = new byte[length];
                Check(BCryptDeriveKeyPBKDF2(alg, p, p.Length, salt, salt.Length, iterations, o, o.Length, 0));
                return o;
            }
            finally { BCryptCloseAlgorithmProvider(alg, 0); }
        }

        // Sin caracteres que se confundan al leerlos en voz alta o en pantalla (0/o, 1/l/i).
        const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

        /// <summary>Contrasena temporal legible: dos grupos de cuatro caracteres (unos 40 bits).</summary>
        public static string ReadablePassword() { return Readable(8); }

        /// <summary>Texto al azar facil de leer. Cada caracter aporta casi 5 bits.</summary>
        public static string Readable(int length)
        {
            var sb = new StringBuilder();
            var b = new byte[1];
            while (sb.Length < length)
            {
                rng.GetBytes(b);
                if (b[0] < 256 / Alphabet.Length * Alphabet.Length) sb.Append(Alphabet[b[0] % Alphabet.Length]);
            }
            return sb.ToString();
        }
        public static string Group(string password) { return password.Length == 8 ? password.Substring(0, 4) + "-" + password.Substring(4) : password; }

        /// <summary>Forma canonica de la contrasena temporal: admite guiones, espacios y mayusculas al escribirla.</summary>
        public static string NormalizeTemporary(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) if (!char.IsWhiteSpace(c) && c != '-') sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }
        public static string NormalizePermanent(string s) { return s.Normalize(NormalizationForm.FormC); }

        internal static void Check(int status) { if (status != 0) throw new CryptographicException("Error criptográfico 0x" + status.ToString("X8")); }

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)] internal static extern int BCryptOpenAlgorithmProvider(out IntPtr alg, string id, string impl, int flags);
        [DllImport("bcrypt.dll")] internal static extern int BCryptCloseAlgorithmProvider(IntPtr alg, int flags);
        [DllImport("bcrypt.dll")] static extern int BCryptDeriveKeyPBKDF2(IntPtr prf, byte[] pw, int pwLen, byte[] salt, int saltLen, long iterations, byte[] key, int keyLen, int flags);
    }

    /// <summary>AES-256-GCM en el sitio, con nonce contador. Un objeto por sentido y por hilo.</summary>
    public sealed unsafe class AesGcm : IDisposable
    {
        public const int TagSize = 16;
        static readonly object gate = new object();
        static IntPtr algorithm;
        IntPtr key;

        [StructLayout(LayoutKind.Sequential)]
        struct AuthInfo
        {
            public int Size, Version;
            public byte* Nonce; public int NonceLength;
            public byte* Aad; public int AadLength;
            public byte* Tag; public int TagLength;
            public byte* MacContext; public int MacContextLength;
            public int AadTotal; public long DataTotal; public int Flags;
        }

        public AesGcm(byte[] secret)
        {
            lock (gate)
                if (algorithm == IntPtr.Zero)
                {
                    IntPtr a;
                    Crypto.Check(Crypto.BCryptOpenAlgorithmProvider(out a, "AES", null, 0));
                    byte[] mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
                    Crypto.Check(BCryptSetProperty(a, "ChainingMode", mode, mode.Length, 0));
                    algorithm = a;
                }
            Crypto.Check(BCryptGenerateSymmetricKey(algorithm, out key, IntPtr.Zero, 0, secret, secret.Length, 0));
        }

        public void Encrypt(ulong counter, byte* aad, int aadLength, byte* data, int length, byte* tag)
        {
            byte* nonce = stackalloc byte[12];
            var info = Info(counter, nonce, aad, aadLength, tag);
            int done;
            Crypto.Check(BCryptEncrypt(key, data, length, ref info, null, 0, data, length, out done, 0));
        }

        /// <summary>Devuelve falso si los datos no son autenticos.</summary>
        public bool Decrypt(ulong counter, byte* aad, int aadLength, byte* data, int length, byte* tag)
        {
            byte* nonce = stackalloc byte[12];
            var info = Info(counter, nonce, aad, aadLength, tag);
            int done;
            return BCryptDecrypt(key, data, length, ref info, null, 0, data, length, out done, 0) == 0;
        }

        static AuthInfo Info(ulong counter, byte* nonce, byte* aad, int aadLength, byte* tag)
        {
            *(int*)nonce = 0;
            for (int i = 0; i < 8; i++) nonce[4 + i] = (byte)(counter >> (56 - i * 8));
            var info = new AuthInfo();
            info.Size = sizeof(AuthInfo); info.Version = 1;
            info.Nonce = nonce; info.NonceLength = 12;
            info.Aad = aad; info.AadLength = aadLength;
            info.Tag = tag; info.TagLength = TagSize;
            return info;
        }

        public void Dispose() { if (key != IntPtr.Zero) { BCryptDestroyKey(key); key = IntPtr.Zero; } }

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)] static extern int BCryptSetProperty(IntPtr obj, string name, byte[] value, int size, int flags);
        [DllImport("bcrypt.dll")] static extern int BCryptGenerateSymmetricKey(IntPtr alg, out IntPtr key, IntPtr obj, int objLen, byte[] secret, int secretLen, int flags);
        [DllImport("bcrypt.dll")] static extern int BCryptDestroyKey(IntPtr key);
        [DllImport("bcrypt.dll")] static extern int BCryptEncrypt(IntPtr key, byte* input, int inputLen, ref AuthInfo info, byte* iv, int ivLen, byte* output, int outputLen, out int done, int flags);
        [DllImport("bcrypt.dll")] static extern int BCryptDecrypt(IntPtr key, byte* input, int inputLen, ref AuthInfo info, byte* iv, int ivLen, byte* output, int outputLen, out int done, int flags);
    }

    /// <summary>
    /// SRP-6a con el grupo de 3072 bits (RFC 3526 n.º 15, generador 5) y SHA-256. La contrasena nunca viaja, y quien
    /// escuche o suplante a un extremo solo puede probar una contrasena por intento de conexion.
    /// </summary>
    public static class Srp
    {
        public const int Size = 384;
        public const int Iterations = 210000;
        const string Prime =
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
            "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
            "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
            "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
            "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";

        public static readonly BigInteger N = BigInteger.Parse("0" + Prime, System.Globalization.NumberStyles.HexNumber);
        public static readonly BigInteger G = new BigInteger(5);
        static readonly BigInteger k = FromBytes(Crypto.Sha256(ToBytes(N), ToBytes(G)));

        public static BigInteger FromBytes(byte[] be)
        {
            var le = new byte[be.Length + 1];
            for (int i = 0; i < be.Length; i++) le[i] = be[be.Length - 1 - i];
            return new BigInteger(le);
        }

        /// <summary>Entero sin signo en 384 bytes, el mas significativo primero.</summary>
        public static byte[] ToBytes(BigInteger v)
        {
            byte[] le = v.ToByteArray();
            var be = new byte[Size];
            for (int i = 0; i < le.Length && i < Size; i++) be[Size - 1 - i] = le[i];
            return be;
        }

        static BigInteger Mod(BigInteger v) { v = BigInteger.Remainder(v, N); return v.Sign < 0 ? v + N : v; }
        static BigInteger Secret() { return FromBytes(Crypto.Random(32)); }

        static BigInteger X(string password, byte[] salt, int iterations) { return FromBytes(Crypto.Pbkdf2(password, salt, iterations, 32)); }

        /// <summary>Lo unico que guarda el equipo controlado: no sirve para entrar en el ni revela la contrasena.</summary>
        public static byte[] Verifier(string password, byte[] salt, int iterations) { return ToBytes(BigInteger.ModPow(G, X(password, salt, iterations), N)); }

        public sealed class Server
        {
            readonly BigInteger v, b;
            public readonly byte[] B;
            public Server(byte[] verifier) { v = FromBytes(verifier); b = Secret(); B = ToBytes(Mod(k * v + BigInteger.ModPow(G, b, N))); }

            /// <summary>Clave compartida en bruto, o null si el dato recibido no es valido.</summary>
            public byte[] Key(byte[] a)
            {
                BigInteger A = FromBytes(a);
                if (Mod(A).IsZero || A >= N) return null;
                BigInteger u = FromBytes(Crypto.Sha256(a, B));
                if (u.IsZero) return null;
                return Crypto.Sha256(ToBytes(BigInteger.ModPow(Mod(A * BigInteger.ModPow(v, u, N)), b, N)));
            }
        }

        public sealed class Client
        {
            readonly BigInteger a;
            public readonly byte[] A;
            public Client() { a = Secret(); A = ToBytes(BigInteger.ModPow(G, a, N)); }

            public byte[] Key(byte[] b, string password, byte[] salt, int iterations)
            {
                BigInteger B = FromBytes(b);
                if (Mod(B).IsZero || B >= N) return null;
                BigInteger u = FromBytes(Crypto.Sha256(A, b));
                if (u.IsZero) return null;
                BigInteger x = X(password, salt, iterations);
                return Crypto.Sha256(ToBytes(BigInteger.ModPow(Mod(B - k * BigInteger.ModPow(G, x, N)), a + u * x, N)));
            }
        }
    }
}
