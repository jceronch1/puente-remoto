// WireGuard (https://www.wireguard.com/papers/wireguard.pdf), con el que se hablan entre si los equipos de una red de Tailscale.
// Cada uno conoce de antemano la clave publica de los demas. Con un saludo de ida y vuelta acuerdan claves nuevas, que duran
// tres minutos, y despues cada paquete va cifrado y numerado. Lo que se pierda por el camino, perdido esta: eso lo arregla
// quien vaya dentro.
//
//   saludo     1 (4), conexion (4), clave de un uso (32), clave propia cifrada (48), hora cifrada (28), firmas (16 y 16)
//   respuesta  2 (4), conexion (4), a cual contesta (4), clave de un uso (32), prueba (16), firmas (16 y 16)
//   galleta    3 (4), a cual contesta (4), al azar (24), galleta cifrada (32): el otro esta agobiado; el proximo saludo la lleva
//   datos      4 (4), conexion (4), numero (8), paquete cifrado, completado con ceros hasta un multiplo de 16
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Puente.Net
{
    /// <summary>Las claves acordadas en un saludo.</summary>
    sealed class WireKeys
    {
        public const double LastMs = 180000, RenewMs = 120000;
        const int Words = 128, Window = (Words - 1) * 64; const long MaxSent = 1L << 60;

        public readonly uint Own, Other; public readonly bool Starter; public readonly double Made = Clock.Ms;
        readonly byte[] send, receive; long sent;
        readonly ulong[] seen = new ulong[Words]; ulong top; // que numeros han llegado ya, de los ultimos ocho mil

        /// <summary>Starter: el saludo lo empezo este equipo.</summary>
        public WireKeys(uint own, uint other, bool starter, byte[] send, byte[] receive) { Own = own; Other = other; Starter = starter; this.send = send; this.receive = receive; }

        public bool Good(double now) { return now - Made < LastMs && Interlocked.Read(ref sent) < MaxSent; }

        /// <summary>
        /// Cifra los n bytes que hay a partir de Wire.Head y pone la cabecera. Detras tiene que haber sitio para completarlo y para
        /// la firma. Devuelve lo que ocupa todo.
        /// </summary>
        public int Seal(byte[] b, int n)
        {
            ulong number = (ulong)(Interlocked.Increment(ref sent) - 1);
            int whole = n + 15 & ~15; Array.Clear(b, Wire.Head + n, whole - n);
            Wire.Put(b, 0, 4); Wire.Put(b, 4, Other); Wire.Put(b, 8, (uint)number); Wire.Put(b, 12, (uint)(number >> 32));
            ChaCha.Seal(send, number, null, b, Wire.Head, whole);
            return Wire.Head + whole + ChaCha.TagSize;
        }

        /// <summary>Lo descifra donde esta y devuelve cuanto ocupa, o -1 si no es autentico o ya habia llegado.</summary>
        public int Open(byte[] b, int n)
        {
            ulong number = Wire.Get(b, 8) | (ulong)Wire.Get(b, 12) << 32;
            return number < (ulong)MaxSent && ChaCha.Open(receive, number, null, b, Wire.Head, n - Wire.Head) && First(number) ? n - Wire.Head - ChaCha.TagSize : -1;
        }

        bool First(ulong number)
        {
            lock (seen)
            {
                if (number + Window < top) return false;
                ulong word = number >> 6, bit = 1UL << (int)(number & 63);
                if (number > top) { ulong w = top >> 6; for (ulong left = Math.Min(word - w, Words); left > 0; left--) seen[++w % Words] = 0; top = number; }
                if ((seen[word % Words] & bit) != 0) return false;
                seen[word % Words] |= bit; return true;
            }
        }
    }

    /// <summary>La conversacion con otro equipo.</summary>
    sealed class Wire
    {
        public const int Head = 16;
        const int HelloSize = 148, AnswerSize = 92, CookieSize = 64, MaxWaiting = 128;
        const double RetryMs = 5000, PatienceMs = 90000, AliveMs = 10000, CookieMs = 120000;
        static readonly byte[] nothing = new byte[0], noKey = new byte[32];

        readonly WireHost host; readonly byte[] other, common, check, jar; readonly Action<byte[], int> send;
        /// <summary>De quien es.</summary>
        public object Owner;

        readonly object gate = new object();
        volatile WireKeys current, previous, next;      // next: acordadas, pero el otro aun no ha demostrado que las tiene
        readonly Queue<byte[]> waiting = new Queue<byte[]>();

        Noise hello; byte[] secret; uint helloId; double helloAt = double.MinValue, since, jitter; bool trying; int tries;
        byte[] signed, cookie; double cookieAt;
        byte[] newest = new byte[12]; double greetedAt = double.MinValue;
        double owed = double.MaxValue, unanswered = double.MaxValue;
        static readonly Random random = new Random();

        public Wire(WireHost host, byte[] other, Action<byte[], int> send)
        {
            this.host = host; this.other = other; this.send = send;
            common = Curve25519.Shared(host.Secret, other) ?? noKey; check = Label("mac1----", other); jar = Label("cookie--", other);
        }

        internal static void Put(byte[] b, int at, uint v) { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24); }
        internal static uint Get(byte[] b, int at) { return (uint)(b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24); }
        internal static byte[] Label(string what, byte[] key) { return Blake2s.Hash(Encoding.ASCII.GetBytes(what), key); }
        internal static Noise Start(byte[] receiver) { return new Noise("Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s").Mix("WireGuard v1 zx2c4 Jason@zx2c4.com").Mix(receiver); }
        static byte[] Part(byte[] b, int at, int n) { return ControlChannel.Part(b, at, n); }

        /// <summary>Hay claves con las que hablar.</summary>
        public bool Ready { get { WireKeys k = current; return k != null && k.Good(Clock.Ms); } }

        // ------------------------------------------------------------ datos

        /// <summary>Envia los n bytes que hay a partir de Head, o los deja esperando a que haya claves.</summary>
        public void Send(byte[] b, int n)
        {
            double now = Clock.Ms; WireKeys k = current;
            if (k == null || !k.Good(now))
            {
                lock (gate)
                {
                    k = current;
                    if (k == null || !k.Good(now))
                    {
                        if (waiting.Count >= MaxWaiting) waiting.Dequeue();
                        waiting.Enqueue(Part(b, Head, n)); Hello(now, false);
                        return;
                    }
                }
            }
            Seal(k, b, n);
            if (n > 0 && unanswered == double.MaxValue) unanswered = now;
            if (k.Starter && now - k.Made > WireKeys.RenewMs) lock (gate) Hello(now, false);
        }

        void Seal(WireKeys k, byte[] b, int n) { owed = double.MaxValue; int size = k.Seal(b, n); send(b, size); }

        // Lo que esperaba, o nada: el otro necesita recibir algo con las claves nuevas para empezar a usarlas.
        void Flush(WireKeys k, bool something)
        {
            if (waiting.Count == 0 && something) Seal(k, new byte[Head + ChaCha.TagSize], 0);
            while (waiting.Count > 0)
            {
                byte[] p = waiting.Dequeue(), b = new byte[Head + p.Length + 15 + ChaCha.TagSize]; Buffer.BlockCopy(p, 0, b, Head, p.Length);
                Seal(k, b, p.Length);
                if (unanswered == double.MaxValue) unanswered = Clock.Ms;
            }
        }

        /// <summary>Descifra un paquete de datos: cuanto ocupa a partir de Head, 0 si solo es una senal de vida o -1 si no vale.</summary>
        internal int Open(byte[] b, int n)
        {
            uint id = Get(b, 4); double now = Clock.Ms;
            WireKeys k = current; if (k == null || k.Own != id) { k = previous; if (k == null || k.Own != id) { k = next; if (k == null || k.Own != id) return -1; } }
            if (now - k.Made > WireKeys.LastMs) return -1;
            int size = k.Open(b, n); if (size < 0) return -1;
            unanswered = double.MaxValue;
            if (k == next)
                lock (gate)
                    if (k == next)
                    {
                        Drop(previous); previous = current; current = k; next = null;
                        Flush(k, false);
                    }
            if (size > 0 && owed == double.MaxValue) owed = now + AliveMs;
            // Quien empezo el saludo lo repite antes de que caduquen las claves, aunque solo reciba.
            if (k.Starter && now - k.Made > WireKeys.LastMs - AliveMs - RetryMs) lock (gate) Hello(now, false);
            return size;
        }

        // ------------------------------------------------------------ saludos

        void Drop(WireKeys k) { if (k != null) host.Forget(k.Own); }

        // La hora, siempre mayor que la anterior: asi nadie puede repetir un saludo viejo.
        static byte[] Time()
        {
            long t = DateTime.UtcNow.Ticks - 621355968000000000L; ulong s = 0x400000000000000AUL + (ulong)(t / 10000000); uint nano = (uint)(t % 10000000 * 100);
            var b = new byte[12]; for (int i = 0; i < 8; i++) b[i] = (byte)(s >> 56 - 8 * i);
            for (int i = 0; i < 4; i++) b[8 + i] = (byte)(nano >> 24 - 8 * i);
            return b;
        }

        // La primera firma demuestra que se sabe a quien se escribe; la segunda, que se ha recibido su galleta.
        void Sign(byte[] b, int at)
        {
            signed = new Blake2s(16, check).Add(b, 0, at).End(); Buffer.BlockCopy(signed, 0, b, at, 16);
            if (cookie != null && Clock.Ms - cookieAt < CookieMs) Buffer.BlockCopy(new Blake2s(16, cookie).Add(b, 0, at + 16).End(), 0, b, at + 16, 16);
        }

        // Cuanto se espera a que contesten a un saludo: al principio menos, por si solo se ha perdido.
        double Patience { get { return tries == 1 ? 1000 : tries == 2 ? 2000 : RetryMs; } }

        // Con gate.
        void Hello(double now, bool again)
        {
            if (now - helloAt < Patience) return;
            if (!again || !trying) since = now; if (!trying) tries = 0;
            trying = true; tries++; helloAt = now; lock (random) jitter = random.Next(334);
            if (hello != null) host.Forget(helloId);
            secret = Curve25519.NewPrivate(); byte[] shown = Curve25519.Public(secret); Noise n = Start(other); n.Blend(shown); n.Mix(shown);
            byte[] who = n.Seal(n.Agree(secret, other), host.Public), when = n.Seal(n.Agree(common), Time());
            hello = n; helloId = host.New(this);
            var b = new byte[HelloSize]; b[0] = 1; Put(b, 4, helloId);
            Buffer.BlockCopy(shown, 0, b, 8, 32); Buffer.BlockCopy(who, 0, b, 40, 48); Buffer.BlockCopy(when, 0, b, 88, 28); Sign(b, 116);
            owed = double.MaxValue; send(b, b.Length);
        }

        /// <summary>Han contestado al saludo.</summary>
        internal void Answered(byte[] b)
        {
            lock (gate)
            {
                if (hello == null || Get(b, 8) != helloId || !host.Signed(b, 60)) return;
                byte[] shown = Part(b, 12, 32), one = Curve25519.Shared(secret, shown), two = Curve25519.Shared(host.Secret, shown); if (one == null || two == null) return;
                var n = new Noise(hello); n.Mix(shown); n.Blend(shown); n.Blend(one); n.Blend(two);
                if (n.Open(n.Agreed(noKey), Part(b, 44, 16)) == null) return;
                byte[][] keys = n.Split(); var k = new WireKeys(helloId, Get(b, 4), true, keys[0], keys[1]);
                hello = null; trying = false; unanswered = double.MaxValue;
                Drop(previous);
                if (next != null) { Drop(current); previous = next; next = null; } else previous = current;
                current = k; Flush(k, true);
            }
        }

        /// <summary>Otro equipo saluda, y ya se sabe que es el.</summary>
        internal void Greeted(Noise n, uint id, byte[] theirs, byte[] when)
        {
            lock (gate)
            {
                double now = Clock.Ms; if (now - greetedAt < 20) return;
                for (int i = 0; i < 12; i++) if (when[i] != newest[i]) { if (when[i] < newest[i]) return; break; } else if (i == 11) return;
                newest = when; greetedAt = now;
                byte[] mine = Curve25519.NewPrivate(), shown = Curve25519.Public(mine), one = Curve25519.Shared(mine, theirs), two = Curve25519.Shared(mine, other); if (one == null || two == null) return;
                n.Mix(shown); n.Blend(shown); n.Blend(one); n.Blend(two); byte[] proof = n.Seal(n.Agreed(noKey), nothing); byte[][] keys = n.Split();
                var k = new WireKeys(host.New(this), id, false, keys[1], keys[0]);
                Drop(next); Drop(previous); previous = null; next = k; unanswered = double.MaxValue; owed = double.MaxValue;
                var b = new byte[AnswerSize]; b[0] = 2; Put(b, 4, k.Own); Put(b, 8, id);
                Buffer.BlockCopy(shown, 0, b, 12, 32); Buffer.BlockCopy(proof, 0, b, 44, 16); Sign(b, 60);
                send(b, b.Length);
            }
        }

        /// <summary>Esta agobiado, y pide que el proximo saludo lleve esto.</summary>
        internal void Cookie(byte[] b)
        {
            lock (gate)
            {
                if (signed == null) return;
                byte[] c = Part(b, 32, 32); if (!ChaCha.OpenLong(jar, Part(b, 8, 24), signed, c, 0, 32)) return;
                Array.Resize(ref c, 16); cookie = c; cookieAt = Clock.Ms;
            }
        }

        /// <summary>Lo que toque segun el tiempo. Hay que llamarlo a menudo.</summary>
        public void Tick(double now)
        {
            if (!trying && owed == double.MaxValue && unanswered == double.MaxValue && current == null && next == null) return;
            lock (gate)
            {
                if (trying && now - helloAt >= Patience + jitter)
                {
                    if (now - since < PatienceMs) Hello(now, true);
                    else { trying = false; host.Forget(helloId); hello = null; waiting.Clear(); }
                }
                WireKeys k = current;
                if (now >= owed) { owed = double.MaxValue; if (k != null && k.Good(now)) Seal(k, new byte[Head + ChaCha.TagSize], 0); }
                if (now - unanswered >= AliveMs + RetryMs) { unanswered = double.MaxValue; Hello(now, false); }
                double old = 3 * WireKeys.LastMs;
                if (k != null && now - k.Made > old) { Drop(k); current = null; }
                k = previous; if (k != null && now - k.Made > WireKeys.LastMs) { Drop(k); previous = null; }
                k = next; if (k != null && now - k.Made > WireKeys.LastMs) { Drop(k); next = null; }
            }
        }

        /// <summary>El otro ha empezado de nuevo: lo acordado antes ya no le sirve, salvo que sea de ahora mismo.</summary>
        public void Renew()
        {
            lock (gate)
            {
                double now = Clock.Ms; bool asked = unanswered != double.MaxValue; if (current == null || now - current.Made < 3000) return;
                Drop(current); Drop(previous); current = previous = null; unanswered = owed = double.MaxValue;
                if (asked) Hello(now, false);
            }
        }

        /// <summary>Ya no se va a hablar mas con el.</summary>
        public void Close() { lock (gate) { Drop(current); Drop(previous); Drop(next); if (hello != null) host.Forget(helloId); current = previous = next = null; hello = null; trying = false; waiting.Clear(); } }
    }

    /// <summary>Las claves de este equipo y sus conversaciones.</summary>
    sealed class WireHost
    {
        public readonly byte[] Secret, Public; readonly byte[] check; readonly Func<byte[], Wire> known;
        readonly ConcurrentDictionary<uint, Wire> talks = new ConcurrentDictionary<uint, Wire>();

        /// <summary>known da la conversacion con quien tenga esa clave publica, o null si no es de la red.</summary>
        public WireHost(byte[] secret, Func<byte[], Wire> known) { Secret = secret; Public = Curve25519.Public(secret); check = Wire.Label("mac1----", Public); this.known = known; }

        internal uint New(Wire w) { while (true) { uint id = BitConverter.ToUInt32(Crypto.Random(4), 0); if (id != 0 && talks.TryAdd(id, w)) return id; } }
        internal void Forget(uint id) { Wire w; talks.TryRemove(id, out w); }
        internal bool Signed(byte[] b, int at) { return Util.Equal(new Blake2s(16, check).Add(b, 0, at).End(), ControlChannel.Part(b, at, 16)); }

        /// <summary>
        /// Llega un paquete. Si trae datos, quedan descifrados a partir de Wire.Head y devuelve de quien son; lo demas lo resuelve
        /// aqui y devuelve null.
        /// </summary>
        public Wire Receive(byte[] b, int n, out int size)
        {
            size = 0; Wire w; if (n < 32 || (b[1] | b[2] | b[3]) != 0) return null;
            switch (b[0])
            {
                case 1: if (n == 148 && Signed(b, 116)) Greeted(b); return null;
                case 2: if (n == 92 && talks.TryGetValue(Wire.Get(b, 8), out w)) w.Answered(b); return null;
                case 3: if (n == 64 && talks.TryGetValue(Wire.Get(b, 4), out w)) w.Cookie(b); return null;
                case 4: if (!talks.TryGetValue(Wire.Get(b, 4), out w)) return null; size = w.Open(b, n); return size > 0 ? w : null;
                default: return null;
            }
        }

        void Greeted(byte[] b)
        {
            byte[] shown = ControlChannel.Part(b, 8, 32), common = Curve25519.Shared(Secret, shown); if (common == null) return;
            Noise n = Wire.Start(Public); n.Blend(shown); n.Mix(shown);
            byte[] who = n.Open(n.Agree(common), ControlChannel.Part(b, 40, 48)); Wire w = who == null ? null : known(who); if (w == null) return;
            common = Curve25519.Shared(Secret, who); if (common == null) return;
            byte[] when = n.Open(n.Agree(common), ControlChannel.Part(b, 88, 28));
            if (when != null) w.Greeted(n, Wire.Get(b, 4), shown, when);
        }
    }
}
