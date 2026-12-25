// HTTP/2 (RFC 9113), justo lo que hace falta para hablar con el servidor de coordinacion de Tailscale: varias peticiones a la vez
// por el mismo canal, una de ellas con una respuesta que no se acaba nunca.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Puente.Net
{
    sealed class Http2 : IDisposable
    {
        const int DataFrame = 0, Headers = 1, Reset = 3, SettingsFrame = 4, PingFrame = 6, GoAway = 7, Window = 8, More = 9;
        const int EndStream = 1, AckFlag = 1, EndHeaders = 4, Padded = 8, Priority = 32;
        const int MaxFrame = 16384, OwnWindow = 4 << 20, MaxWaiting = 64 << 20;

        readonly ControlChannel channel; readonly Action close;
        readonly object gate = new object(), sending = new object();
        readonly Dictionary<int, Call> calls = new Dictionary<int, Call>();
        int next = 1, room = 65535, start = 65535, heard; bool leaving; string broken;

        /// <summary>Una peticion en marcha.</summary>
        public sealed class Call : IDisposable
        {
            readonly Http2 owner; internal int Id, Room, Heard, Waiting; internal bool Ended; internal string Broken;
            internal readonly Queue<byte[]> Body = new Queue<byte[]>(); byte[] now; int at;
            /// <summary>Codigo de la respuesta, y los segundos que pide esperar.</summary>
            public int Status, RetryAfter;

            internal Call(Http2 owner) { this.owner = owner; }

            /// <summary>Espera a que empiece la respuesta. Falso si no ha llegado aun.</summary>
            public bool Answered(int timeoutMs)
            {
                double limit = Clock.Ms + timeoutMs;
                lock (owner.gate)
                {
                    while (Status == 0)
                    {
                        if (Broken != null) throw new IOException(Broken);
                        int left = (int)(limit - Clock.Ms); if (left <= 0) return false;
                        Monitor.Wait(owner.gate, left);
                    }
                }
                return true;
            }

            /// <summary>Lo siguiente de la respuesta; 0 si se ha acabado.</summary>
            public int Read(byte[] b, int to, int count, int timeoutMs)
            {
                lock (owner.gate)
                {
                    double limit = Clock.Ms + timeoutMs;
                    while (now == null || at == now.Length)
                    {
                        if (Body.Count > 0) { now = Body.Dequeue(); Waiting -= now.Length; at = 0; continue; }
                        if (Ended) return 0;
                        if (Broken != null) throw new IOException(Broken);
                        int left = (int)(limit - Clock.Ms); if (left <= 0 || !Monitor.Wait(owner.gate, left)) throw new IOException("Tailscale ha dejado de contestar");
                    }
                    int n = Math.Min(count, now.Length - at); Buffer.BlockCopy(now, at, b, to, n); at += n;
                    return n;
                }
            }

            /// <summary>Justo esos bytes.</summary>
            public byte[] Take(int n, int timeoutMs)
            {
                var b = new byte[n];
                for (int i = 0; i < n; ) { int c = Read(b, i, n - i, timeoutMs); if (c == 0) throw new IOException("Tailscale ha dejado de contar novedades"); i += c; }
                return b;
            }

            /// <summary>Todo lo que quede, hasta un maximo.</summary>
            public byte[] All(int max, int timeoutMs)
            {
                using (var m = new MemoryStream())
                {
                    var b = new byte[8192]; int n;
                    while ((n = Read(b, 0, b.Length, timeoutMs)) > 0) { m.Write(b, 0, n); if (m.Length > max) throw new IOException("Respuesta demasiado larga de Tailscale"); }
                    return m.ToArray();
                }
            }

            /// <summary>Se deja de escuchar.</summary>
            public void Dispose()
            {
                bool open; lock (owner.gate) { open = owner.calls.Remove(Id) && !Ended && owner.broken == null; if (Broken == null) Broken = "Cancelado"; Monitor.PulseAll(owner.gate); }
                if (open) try { owner.Frame(Reset, 0, Id, new byte[] { 0, 0, 0, 8 }, 0, 4); } catch (IOException) { } catch (ObjectDisposedException) { }
            }
        }

        public Http2(ControlChannel channel, Action close)
        {
            this.channel = channel; this.close = close;
            byte[] hello = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"); channel.Write(hello, 0, hello.Length);
            // Sin tabla de cabeceras, sin envios por su cuenta y con sitio para una lista de equipos larga.
            Frame(SettingsFrame, 0, 0, new byte[] { 0, 1, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 4, 0, OwnWindow >> 16, 0, 0 }, 0, 18);
            Grow(0, OwnWindow - 65535);
            Util.Start("Tailscale cuenta recibe", ThreadPriority.Normal, Loop);
        }

        /// <summary>Se pueden hacer mas peticiones.</summary>
        public bool Alive { get { lock (gate) return broken == null && !leaving; } }

        static int Big(byte[] b, int at) { return b[at] << 24 | b[at + 1] << 16 | b[at + 2] << 8 | b[at + 3]; }
        static byte[] Big(int v) { return new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; }
        void Grow(int id, int by) { Frame(Window, 0, id, Big(by), 0, 4); }
        /// <summary>Algo que enviar para que ningun router olvide la conexion, y enterarse si se ha perdido.</summary>
        public void Ping() { Frame(PingFrame, 0, 0, new byte[8], 0, 8); }

        void Frame(int type, int flags, int id, byte[] b, int at, int n)
        {
            var f = new byte[9 + n]; f[0] = (byte)(n >> 16); f[1] = (byte)(n >> 8); f[2] = (byte)n; f[3] = (byte)type; f[4] = (byte)flags;
            Buffer.BlockCopy(Big(id), 0, f, 5, 4); Buffer.BlockCopy(b, at, f, 9, n);
            lock (sending) channel.Write(f, 0, f.Length);
        }

        // ------------------------------------------------------------ peticiones

        // Las cabeceras van siempre completas, con el nombre por su numero en la tabla fija si lo tiene.
        static void Number(Packet p, int first, int bits, int v)
        {
            int max = (1 << bits) - 1;
            if (v < max) { p.U8(first | v); return; }
            p.U8(first | max); for (v -= max; v >= 128; v >>= 7) p.U8(v & 127 | 128);
            p.U8(v);
        }
        static void Text(Packet p, string s) { byte[] b = Encoding.ASCII.GetBytes(s); Number(p, 0, 7, b.Length); p.Raw(b, 0, b.Length); }
        static void Header(Packet p, int name, string value) { Number(p, 0, 4, name); Text(p, value); }

        /// <summary>balance es la clave del equipo: el servidor reparte por ella el trabajo entre sus maquinas.</summary>
        public Call Send(string method, string host, string path, string balance, byte[] body)
        {
            var c = new Call(this); bool alone = body == null || body.Length == 0;
            using (var p = new Packet(512))
            {
                Header(p, 2, method); p.U8(0x87); Header(p, 1, host); Header(p, 4, path); Header(p, 58, "Puente");
                if (!alone) { Header(p, 31, "application/json"); Header(p, 28, body.Length.ToString()); }
                if (balance != null) { p.U8(0); Text(p, "ts-lb"); Text(p, balance); }
                lock (sending) // los numeros tienen que salir en orden
                {
                    lock (gate)
                    {
                        if (broken != null || leaving) throw new IOException(broken ?? "Tailscale va a cerrar la conexión");
                        c.Id = next; next += 2; c.Room = start; calls[c.Id] = c;
                    }
                    Frame(Headers, EndHeaders | (alone ? EndStream : 0), c.Id, p.Data, 0, p.Size);
                }
            }
            for (int at = 0; !alone && at < body.Length; )
            {
                int n;
                lock (gate)
                {
                    while (c.Broken == null && Math.Min(room, c.Room) <= 0) if (!Monitor.Wait(gate, 15000)) throw new IOException("Tailscale no contesta");
                    if (c.Broken != null) throw new IOException(c.Broken);
                    n = Math.Min(Math.Min(room, c.Room), Math.Min(MaxFrame, body.Length - at)); room -= n; c.Room -= n;
                }
                Frame(DataFrame, at + n == body.Length ? EndStream : 0, c.Id, body, at, n); at += n;
            }
            return c;
        }

        // ------------------------------------------------------------ respuestas

        byte[] Take(int n) { var b = new byte[n]; for (int i = 0; i < n; ) i += channel.Read(b, i, n - i); return b; }

        void Loop()
        {
            string why = "Tailscale ha cerrado la conexión";
            try
            {
                // Antes que nada puede enviar un reto para la clave del equipo, que solo hace falta si se responde a el.
                byte[] h = Take(9);
                if (h[0] == 0xFF && h[1] == 0xFF && h[2] == 0xFF && h[3] == 'T' && h[4] == 'S') { int n = Big(h, 5); if (n < 0 || n > 10 << 20) throw new IOException("Mensaje no válido de Tailscale"); Take(n); h = Take(9); }
                byte[] headers = null; int headersOf = 0; bool last = false;
                while (true)
                {
                    int n = h[0] << 16 | h[1] << 8 | h[2], type = h[3], flags = h[4], id = Big(h, 5) & int.MaxValue;
                    if (n > MaxFrame) throw new IOException("Trama demasiado larga de Tailscale");
                    byte[] b = Take(n);
                    int at = 0, end = n;
                    if ((type == DataFrame || type == Headers) && (flags & Padded) != 0) { at = 1; end = n < 1 ? -1 : n - b[0]; }
                    if (type == Headers && (flags & Priority) != 0) at += 5;
                    if (end < at) throw new IOException("Trama no válida de Tailscale");
                    switch (type)
                    {
                        case DataFrame: Arrived(id, b, at, end - at, n, (flags & EndStream) != 0); break;
                        case Headers: headers = ControlChannel.Part(b, at, end - at); headersOf = id; last = (flags & EndStream) != 0; break;
                        case More:
                            if (headers == null || id != headersOf || headers.Length + n > 1 << 20) throw new IOException("Trama no válida de Tailscale");
                            Array.Resize(ref headers, headers.Length + n); Buffer.BlockCopy(b, 0, headers, headers.Length - n, n);
                            break;
                        case Reset: lock (gate) { Call c; if (calls.TryGetValue(id, out c)) { c.Broken = "Tailscale ha cortado la petición"; calls.Remove(id); Monitor.PulseAll(gate); } } break;
                        case SettingsFrame: if ((flags & AckFlag) == 0) { Agree(b); Frame(SettingsFrame, AckFlag, 0, b, 0, 0); } break;
                        case PingFrame: if ((flags & AckFlag) == 0) Frame(PingFrame, AckFlag, 0, b, 0, n); break;
                        case GoAway: lock (gate) leaving = true; break;
                        case Window: if (n == 4) lock (gate) { Call c; int by = Big(b, 0) & int.MaxValue; if (id == 0) room += by; else if (calls.TryGetValue(id, out c)) c.Room += by; Monitor.PulseAll(gate); } break;
                    }
                    if ((type == Headers || type == More) && (flags & EndHeaders) != 0) { Answered(headersOf, headers, last); headers = null; }
                    h = Take(9);
                }
            }
            catch (IOException e) { why = e.Message; }
            catch (ObjectDisposedException) { }
            catch (IndexOutOfRangeException) { why = "Mensaje no válido de Tailscale"; }
            finally { Break(why); }
        }

        void Break(string why)
        {
            lock (gate)
            {
                if (broken == null) broken = why;
                foreach (Call c in calls.Values) if (!c.Ended && c.Broken == null) c.Broken = why;
                calls.Clear(); Monitor.PulseAll(gate);
            }
            close();
        }
        public void Dispose() { Break("Cancelado"); }

        void Agree(byte[] b)
        {
            for (int i = 0; i + 6 <= b.Length; i += 6)
                if (b[i] == 0 && b[i + 1] == 4) lock (gate) { int v = Big(b, i + 2), more = v - start; start = v; foreach (Call c in calls.Values) c.Room += more; Monitor.PulseAll(gate); }
        }

        void Arrived(int id, byte[] b, int at, int n, int whole, bool last)
        {
            int one = 0, all = 0;
            lock (gate)
            {
                heard += whole; if (heard > OwnWindow / 8) { all = heard; heard = 0; }
                Call c;
                if (calls.TryGetValue(id, out c))
                {
                    if (n > 0) { c.Body.Enqueue(ControlChannel.Part(b, at, n)); c.Waiting += n; }
                    if (c.Waiting > MaxWaiting) throw new IOException("Respuesta demasiado larga de Tailscale");
                    c.Heard += whole; if (c.Heard > OwnWindow / 8) { one = c.Heard; c.Heard = 0; }
                    if (last) { c.Ended = true; calls.Remove(id); one = 0; }
                    Monitor.PulseAll(gate);
                }
            }
            if (one > 0) Grow(id, one);
            if (all > 0) Grow(0, all);
        }

        // De las cabeceras solo interesan el resultado y cuanto esperar. No se guardan las que el servidor quiera repetir luego por
        // su numero: se le ha dicho que aqui no hay sitio para ninguna.
        void Answered(int id, byte[] b, bool last)
        {
            int status = 0, wait = 0;
            for (int i = 0; i < b.Length; )
            {
                int first = b[i];
                if (first >= 128) { int n = Number(b, ref i, 7); if (n >= 8 && n <= 14) status = new[] { 200, 204, 206, 304, 400, 404, 500 }[n - 8]; continue; }
                if (first >> 5 == 1) { Number(b, ref i, 5); continue; }
                int name = Number(b, ref i, first >= 64 ? 6 : 4);
                if (name == 0) Digits(b, ref i);
                int value = Digits(b, ref i);
                if (name >= 8 && name <= 14) status = value;
                if (name == 53) wait = Math.Max(0, value);
            }
            if (status < 200) return;
            lock (gate)
            {
                Call c; if (!calls.TryGetValue(id, out c)) return;
                c.Status = status; c.RetryAfter = wait;
                if (last) { c.Ended = true; calls.Remove(id); }
                Monitor.PulseAll(gate);
            }
        }

        static int Number(byte[] b, ref int i, int bits)
        {
            int max = (1 << bits) - 1, v = b[i++] & max;
            if (v < max) return v;
            for (int shift = 0; ; shift += 7) { if (shift > 21) throw new IOException("Mensaje no válido de Tailscale"); int c = b[i++]; v += (c & 127) << shift; if (c < 128) return v; }
        }

        // Un texto, normal o comprimido (RFC 7541): si es un numero lo da, y si no, -1.
        static int Digits(byte[] b, ref int i)
        {
            bool packed = b[i] >= 128; int n = Number(b, ref i, 7), end = i + n, v = 0, count = 0;
            if (end > b.Length) throw new IOException("Mensaje no válido de Tailscale");
            if (!packed) { for (; i < end; i++) { if (b[i] < '0' || b[i] > '9' || ++count > 8) { i = end; return -1; } v = v * 10 + b[i] - '0'; } return count == 0 ? -1 : v; }
            // Las cifras ocupan 5 bits (0, 1 y 2) o 6 (las demas); se acaba con unos.
            int from = i * 8, stop = end * 8; i = end;
            while (stop - from >= 5)
            {
                int five = 0; for (int k = 0; k < 5; k++) five = five << 1 | b[from + k >> 3] >> 7 - (from + k & 7) & 1;
                if (five <= 2) { v = v * 10 + five; from += 5; }
                else
                {
                    if (stop - from < 6) return five == 31 && count > 0 ? v : -1;
                    int six = five << 1 | b[from + 5 >> 3] >> 7 - (from + 5 & 7) & 1;
                    if (six == 63 && count > 0 && stop - from < 8) return v;
                    if (six < 25 || six > 31) return -1;
                    v = v * 10 + six - 22; from += 6;
                }
                if (++count > 8) return -1;
            }
            return count == 0 ? -1 : v;
        }
    }
}
