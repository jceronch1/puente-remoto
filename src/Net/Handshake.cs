// Saludo inicial: comprueba la contrasena en los dos sentidos y acuerda las claves de cifrado de la sesion.
//
//   visor  -> equipo : "PNTE", version
//   equipo -> visor  : "PNTE", version, estado, etiqueta del equipo, sal, iteraciones, y por cada contrasena activa: clase y B
//   visor  -> equipo : A, azar y una prueba por cada contrasena activa
//   equipo -> visor  : estado y su propia prueba
//
// Las claves dependen de todo lo intercambiado (se resume en un hash), de modo que nadie puede alterar nada
// por el camino sin que la conexion falle.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Puente.Net
{
    public enum AuthStatus : byte { Ok = 0, WrongPassword = 1, Locked = 2, Rejected = 3, NoPassword = 4, VersionMismatch = 5, Busy = 6 }

    public enum PasswordKind : byte { Temporary = 1, Permanent = 2 }

    public sealed class Verifier
    {
        public PasswordKind Kind;
        public byte[] Value;
    }

    public sealed class AuthException : Exception
    {
        public readonly AuthStatus Status;
        public readonly int Seconds;
        public AuthException(AuthStatus status, int seconds, string message) : base(message) { Status = status; Seconds = seconds; }
    }

    /// <summary>En esa direccion hay otro equipo distinto del que se buscaba.</summary>
    public sealed class OtherHostException : Exception
    {
        public OtherHostException() : base("En esa dirección hay ahora un equipo distinto del que guardaste.") { }
    }

    public sealed class SessionKeys
    {
        public byte[] ToHost, ToViewer;
        public PasswordKind Used;
    }

    public static class Handshake
    {
        public const int Version = 1;
        const int MaxFrame = 4096;
        const int SaltSize = 16;
        static readonly byte[] magic = Encoding.ASCII.GetBytes("PNTE");

        // ------------------------------------------------------------ mensajes sin cifrar

        static void WriteFrame(Socket s, Packet p, List<byte[]> transcript)
        {
            var b = new byte[p.Size + 2];
            b[0] = (byte)p.Size; b[1] = (byte)(p.Size >> 8);
            Buffer.BlockCopy(p.Data, 0, b, 2, p.Size);
            p.Dispose();
            if (transcript != null) transcript.Add(b);
            SendAll(s, b, b.Length);
        }

        static Reader ReadFrame(Socket s, List<byte[]> transcript)
        {
            var h = new byte[2];
            ReceiveAll(s, h, 0, 2);
            int n = h[0] | (h[1] << 8);
            if (n < 1 || n > MaxFrame) throw new InvalidDataException("Saludo no válido");
            var b = new byte[n + 2];
            b[0] = h[0]; b[1] = h[1];
            ReceiveAll(s, b, 2, n);
            if (transcript != null) transcript.Add(b);
            return new Reader(b, 2, b.Length);
        }

        public static void SendAll(Socket s, byte[] b, int count)
        {
            for (int done = 0; done < count; ) done += s.Send(b, done, count - done, SocketFlags.None);
        }

        public static void ReceiveAll(Socket s, byte[] b, int offset, int count)
        {
            while (count > 0)
            {
                int n = s.Receive(b, offset, count, SocketFlags.None);
                if (n <= 0) throw new EndOfStreamException("El otro equipo ha cerrado la conexión");
                offset += n; count -= n;
            }
        }

        static void CheckMagic(Reader r) { foreach (byte m in magic) if (r.U8() != m) throw new InvalidDataException("El otro extremo no es Puente"); }

        static void Derive(byte[] shared, byte[] transcript, out byte[] confirm, out SessionKeys keys)
        {
            confirm = Crypto.Hkdf(shared, transcript, "puente v1 confirmacion", 32);
            keys = new SessionKeys();
            keys.ToHost = Crypto.Hkdf(shared, transcript, "puente v1 visor-equipo", 32);
            keys.ToViewer = Crypto.Hkdf(shared, transcript, "puente v1 equipo-visor", 32);
        }
        static byte[] ViewerProof(byte[] confirm) { return Crypto.Hmac(confirm, Encoding.ASCII.GetBytes("visor")); }
        static byte[] HostProof(byte[] confirm) { return Crypto.Hmac(confirm, Encoding.ASCII.GetBytes("equipo")); }

        // ------------------------------------------------------------ equipo controlado

        /// <summary>
        /// Atiende a un visor. lockedFor indica cuantos segundos faltan para volver a admitir intentos de esa direccion;
        /// result recibe si acerto, y devuelve el estado que se le comunica.
        /// </summary>
        public static SessionKeys Accept(Socket s, byte[] tag, byte[] salt, int iterations, IList<Verifier> verifiers, int lockedFor, Func<bool, AuthStatus> result, out AuthStatus status)
        {
            var log = new List<byte[]>();
            Reader r = ReadFrame(s, log);
            CheckMagic(r);
            int version = r.U8();

            status = version != Version ? AuthStatus.VersionMismatch : lockedFor > 0 ? AuthStatus.Locked : verifiers.Count == 0 ? AuthStatus.NoPassword : AuthStatus.Ok;
            var p = new Packet(1024);
            p.Raw(magic, 0, 4).U8(Version).U8((int)status).Blob(tag);
            if (status != AuthStatus.Ok) { p.I32(lockedFor); WriteFrame(s, p, null); return null; }

            var servers = new List<Srp.Server>();
            p.Blob(salt).I32(iterations).U8(verifiers.Count);
            foreach (Verifier v in verifiers) { var sv = new Srp.Server(v.Value); servers.Add(sv); p.U8((int)v.Kind).Raw(sv.B, 0, Srp.Size); }
            p.Raw(Crypto.Random(32), 0, 32);
            WriteFrame(s, p, log);

            r = ReadFrame(s, null);
            byte[] a = r.Raw(Srp.Size), nonce = r.Raw(32);
            byte[] transcript = Crypto.Sha256(Crypto.Sha256(log[0]), Crypto.Sha256(log[1]), a, nonce);
            SessionKeys keys = null;
            byte[] confirm = null;
            for (int i = 0; i < servers.Count; i++)
            {
                byte[] proof = r.Raw(32), shared = servers[i].Key(a);
                if (shared == null) continue;
                byte[] c; SessionKeys k;
                Derive(shared, transcript, out c, out k);
                if (Util.Equal(proof, ViewerProof(c))) { confirm = c; keys = k; k.Used = verifiers[i].Kind; }
            }

            status = result(keys != null);
            p = new Packet(64);
            p.U8((int)status).I32(0);
            if (keys != null && status == AuthStatus.Ok) p.Raw(HostProof(confirm), 0, 32);
            WriteFrame(s, p, null);
            return status == AuthStatus.Ok ? keys : null;
        }

        // ------------------------------------------------------------ visor

        /// <summary>
        /// Se identifica ante el equipo. Si expectedTag no es null y contesta otro equipo, se abandona antes de enviar
        /// ninguna prueba. tag devuelve la etiqueta del que ha contestado.
        /// </summary>
        public static SessionKeys Connect(Socket s, string password, byte[] expectedTag, out byte[] tag)
        {
            var log = new List<byte[]>();
            var p = new Packet(64);
            p.Raw(magic, 0, 4).U8(Version);
            WriteFrame(s, p, log);

            Reader r = ReadFrame(s, log);
            CheckMagic(r);
            r.U8();
            var status = (AuthStatus)r.U8();
            tag = r.Blob(32);
            if (expectedTag != null && expectedTag.Length > 0 && !Util.Equal(tag, expectedTag)) throw new OtherHostException();
            if (status != AuthStatus.Ok) throw Failure(status, r.I32());
            byte[] salt = r.Blob(64);
            int iterations = r.I32(), count = r.U8();
            // Un equipo falso no puede pedir una derivacion debil ni una que bloquee el visor.
            if (salt.Length < SaltSize || iterations < 100000 || iterations > 5000000 || count < 1 || count > 2) throw new InvalidDataException("Saludo no válido");

            var client = new Srp.Client();
            byte[] nonce = Crypto.Random(32);
            byte[] transcript = Crypto.Sha256(Crypto.Sha256(log[0]), Crypto.Sha256(log[1]), client.A, nonce);
            p = new Packet(1024);
            p.Raw(client.A, 0, Srp.Size).Raw(nonce, 0, 32);
            var confirms = new List<byte[]>();
            var keys = new List<SessionKeys>();
            for (int i = 0; i < count; i++)
            {
                var kind = (PasswordKind)r.U8();
                byte[] b = r.Raw(Srp.Size);
                byte[] shared = client.Key(b, kind == PasswordKind.Temporary ? Crypto.NormalizeTemporary(password) : Crypto.NormalizePermanent(password), salt, iterations);
                if (shared == null) throw new InvalidDataException("Saludo no válido");
                byte[] c; SessionKeys k;
                Derive(shared, transcript, out c, out k);
                k.Used = kind;
                confirms.Add(c); keys.Add(k);
                p.Raw(ViewerProof(c), 0, 32);
            }
            WriteFrame(s, p, null);

            r = ReadFrame(s, null);
            status = (AuthStatus)r.U8();
            int seconds = r.I32();
            if (status != AuthStatus.Ok) throw Failure(status, seconds);
            byte[] proof = r.Raw(32);
            for (int i = 0; i < count; i++) if (Util.Equal(proof, HostProof(confirms[i]))) return keys[i];
            // Dice que si, pero no conoce la contrasena: alguien se hace pasar por el equipo.
            throw new AuthException(AuthStatus.WrongPassword, 0, "El equipo remoto no ha podido demostrar que conoce la contraseña. Podría no ser quien dice ser.");
        }

        static AuthException Failure(AuthStatus s, int seconds)
        {
            switch (s)
            {
                case AuthStatus.WrongPassword: return new AuthException(s, 0, "La contraseña no es correcta.");
                case AuthStatus.Locked: return new AuthException(s, seconds, "Demasiados intentos fallidos. Vuelve a probar dentro de " + Util.Duration(seconds) + ".");
                case AuthStatus.Rejected: return new AuthException(s, 0, "En el otro equipo han rechazado la conexión.");
                case AuthStatus.NoPassword: return new AuthException(s, 0, "El otro equipo no tiene activado el acceso.");
                case AuthStatus.VersionMismatch: return new AuthException(s, 0, "El otro equipo usa una versión distinta de Puente. Copia la misma en los dos.");
                case AuthStatus.Busy: return new AuthException(s, 0, "El otro equipo está atendiendo demasiadas conexiones. Prueba dentro de un momento.");
                default: return new AuthException(s, seconds, "El otro equipo ha rechazado la conexión.");
            }
        }
    }
}
