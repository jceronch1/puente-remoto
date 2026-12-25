// Conexion fiable y ordenada sobre datagramas: lo mismo que da TCP, pero por el camino que se han abierto los dos equipos a
// traves de sus routers, por donde TCP no pasa. Lo que viaja ya va cifrado por el canal que la usa.
//
//   datos  tipo, conexion (8), envio (4), primer envio sin resolver (4), trozo (4), contenido (vacio: fin)
//   sonda  tipo, conexion (8), envio (4), primer envio sin resolver (4)
//   acuse  tipo, conexion (8), ultimo envio recibido (4), hace cuanto (2), primer trozo que falta (4), trozos que caben (2),
//          tramos (1), y de cada tramo de envios recibidos, del ultimo al primero: los que faltan antes (2) y los que tiene (2)
//   fin    tipo, conexion (8)
//
// Cada envio lleva un numero nuevo aunque repita un trozo perdido: asi se sabe siempre a cual contesta un acuse. El ritmo no
// se decide por las perdidas, que en una wifi son normales, sino midiendo cuanto llega de verdad y cuanto tarda (como el BBR
// de Google): se envia a la velocidad del tramo mas lento, sin llenar la cola de ningun router, y un clic no espera detras de
// un archivo.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Puente.Native;
using System.Threading;

namespace Puente.Net
{
    public sealed class UdpLink : IDisposable
    {
        public const byte Data = 0x51, Ack = 0x52, Ping = 0x53, End = 0x54;
        const int Head = 21, Body = 1200 - Head, Ring = 1 << 14, Mask = Ring - 1, MaxFlight = 12000 * Body, MaxRanges = 60;
        const int Capacity = 8192;             // trozos que se guardan a la espera de que se lean
        /// <summary>Solo para pruebas: se acaba de crear uno.</summary>
        public static Action<UdpLink> TestNew;
        const double DeadMs = 12000, AliveMs = 3000, AckMs = 4;

        struct Sent { public long Number, Segment, Delivered; public int Size, Prev, Next; public double At, DeliveredAt, FirstAt; public bool Limited; }
        struct Piece { public byte[] Data; public int Size; public bool Done; }

        readonly object gate = new object();
        readonly Datagrams net;
        readonly ulong own, other;
        readonly Ep to;
        readonly Stack<byte[]> spare = new Stack<byte[]>();
        // El hilo que envia espera en wake; quien escribe o lee, en gate. Solo se les despierta cuando tienen algo que hacer.
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        bool asleep, writing, readers;
        bool closed;
        /// <summary>Se llama una vez, cuando ya no queda nada de ella.</summary>
        public Action Finished;

        public Ep Remote { get { return to; } }
        public bool Closed { get { lock (gate) return closed; } }
        public double Rtt { get { lock (gate) return srtt; } }
        /// <summary>Datos enviados y, de ellos, repetidos por haberse perdido.</summary>
        public long BytesSent, BytesRepeated;
        /// <summary>Estimacion del caudal, en bytes por milisegundo.</summary>
        public double Rate { get { lock (gate) return bw; } }

        /// <summary>Como va, para el registro.</summary>
        public override string ToString()
        {
            lock (gate) return string.Format("{0} {1:0.0} Mbps, {2:0} ms (mejor {3:0}), {4:0} KB en camino de {5:0}, {6}{7}", mode, bw * 8 / 1000, srtt, minRtt == double.MaxValue ? 0 : minRtt, flight / 1000.0, Window() / 1000.0, mode == Mode.Steady ? "fase " + phase : "", calm ? "" : Clock.Ms < rivalUntil ? " rival" : " cola");
        }

        public UdpLink(Datagrams net, ulong own, ulong other, Ep to)
        {
            this.net = net; this.own = own; this.other = other; this.to = to;
            lastHeard = deliveredAt = firstAt = minAt = calmAt = Clock.Ms; // y lastSaid no: lo primero es dar senales de vida
            Action<UdpLink> made = TestNew; if (made != null) made(this);
            Util.Start("Enlace", ThreadPriority.AboveNormal, Loop);
        }

        static void Put(byte[] b, int at, long v, int n) { for (int i = 0; i < n; i++) { b[at + i] = (byte)v; v >>= 8; } }
        static uint U32(byte[] b, int at) { return (uint)(b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24); }
        static int U16(byte[] b, int at) { return b[at] | b[at + 1] << 8; }
        internal static ulong Id(byte[] b, int at) { return U32(b, at) | (ulong)U32(b, at + 4) << 32; }
        internal static void Id(byte[] b, int at, ulong v) { Put(b, at, (long)v, 8); }
        // Los numeros viajan con 32 bits: el completo es el mas cercano al que se espera.
        static long Expand(uint v, long near) { return near + (int)(v - (uint)near); }

        void Wake() { if (asleep) { asleep = false; wake.Set(); } }

        byte[] Rent() { return spare.Count > 0 ? spare.Pop() : new byte[Body]; }
        void Free(byte[] b) { if (b != null && spare.Count < 2048) spare.Push(b); }

        // ------------------------------------------------------------ lo que se envia

        readonly Piece[] outgoing = new Piece[Ring];
        long oldest, fresh, written;           // primer trozo sin confirmar, primero sin enviar y primero sin escribir
        long limit = 64;                       // el otro equipo no admite trozos a partir de este
        bool finishing;
        readonly SortedSet<long> again = new SortedSet<long>(); // trozos perdidos que hay que repetir

        readonly Sent[] sent = new Sent[Ring];
        long number = 1;                       // proximo envio
        int first = -1, last = -1;             // envios de los que aun no se sabe nada, en orden
        readonly Queue<long> lost = new Queue<long>(); // dados por perdidos hace poco
        long top;                              // el ultimo envio confirmado
        int flight, reorder = 3, probes;
        double srtt, rttVar, lossAt = double.MaxValue, probeFrom;

        double lastHeard, lastSaid;

        /// <summary>Escribe, esperando si el camino no da mas de si. Falso si la conexion se ha cerrado.</summary>
        public bool Write(byte[] data, int offset, int count)
        {
            lock (gate)
            {
                while (count > 0)
                {
                    // Poco por delante: lo que espera turno espera en el canal, que deja pasar antes lo urgente.
                    while (!closed && !finishing && !Fits()) { writing = true; Wake(); Monitor.Wait(gate); }
                    if (closed || finishing) return false;
                    int i = (int)((written - 1) & Mask), n;
                    if (written > fresh && outgoing[i].Size < Body)
                    {
                        n = Math.Min(count, Body - outgoing[i].Size); // cabe en el ultimo, que aun no ha salido
                        Buffer.BlockCopy(data, offset, outgoing[i].Data, outgoing[i].Size, n); outgoing[i].Size += n;
                    }
                    else
                    {
                        n = Math.Min(count, Body); i = (int)(written++ & Mask);
                        outgoing[i].Data = Rent(); outgoing[i].Size = n; outgoing[i].Done = false;
                        Buffer.BlockCopy(data, offset, outgoing[i].Data, 0, n);
                    }
                    offset += n; count -= n;
                }
                Wake();
                return true;
            }
        }

        bool Fits() { return (written - fresh) * Body < Math.Max(24 * 1024, Pace() * 6) && written - oldest < Ring - 2; }

        /// <summary>No se va a escribir mas.</summary>
        public void Finish()
        {
            lock (gate)
            {
                if (closed || finishing) return;
                int i = (int)(written++ & Mask);
                outgoing[i].Data = Rent(); outgoing[i].Size = 0; outgoing[i].Done = false;
                finishing = true;
                Wake();
            }
        }

        // Envia todo lo que toque y duerme hasta lo siguiente.
        void Loop() { Win32.timeBeginPeriod(1); try { Pump(); } finally { Win32.timeEndPeriod(1); } }

        void Pump()
        {
            var packet = new byte[1200]; bool paced = false; double slept = 0;
            while (true)
            {
                int size = 0; double wait;
                lock (gate)
                {
                    double now = Clock.Ms; asleep = false;
                    if (closed) return;
                    if (now - lastHeard > DeadMs) { Shut(); return; }
                    if (now >= lossAt) Lost(now);
                    // El reloj de Windows puede despertar tarde: lo que no se ha enviado entretanto se puede enviar de golpe.
                    if (paced) { credit = Math.Max(credit, Math.Min(20, now - slept)); paced = false; }
                    wait = Math.Min(lastHeard + DeadMs, lastSaid + AliveMs) - now;
                    if (ackDue < double.MaxValue) { if (now >= ackDue) { size = Acknowledge(packet, now); lastSaid = now; } else wait = Math.Min(wait, ackDue - now); }
                    if (size == 0)
                    {
                        double probe = first < 0 ? double.MaxValue : probeFrom + (srtt == 0 ? 300 : srtt + Math.Max(4 * rttVar, 3) + AckMs + 8) * (1 << Math.Min(probes, 6));
                        bool blocked = fresh < written && fresh >= limit && again.Count == 0; // el otro equipo esta lleno: hay que preguntarle
                        if (blocked && first < 0) probe = lastSaid + 300;
                        if (now >= probe)
                        {
                            if (++probes == 4) Collapse();
                            probeFrom = now;
                            long s = first >= 0 ? sent[first].Segment : -1;
                            size = Emit(packet, s >= oldest && !outgoing[s & Mask].Done ? s : -1, now);
                        }
                        else
                        {
                            wait = Math.Min(wait, Math.Min(probe, lossAt) - now);
                            long s = again.Count > 0 ? again.Min : fresh < Math.Min(written, limit) ? fresh : -1;
                            if (s < 0) { if (flight < Window()) limitedUntil = delivered + flight + 1; } // no hay nada que enviar: no mide el camino
                            else if (flight < Window() && number - Oldest() < Ring - 1)
                            {
                                double pace = Pace(), from = now - Math.Max(credit, Math.Max(1.5, 12 * 1200 / pace));
                                if (turn < from) turn = from;
                                if (turn <= now) { credit = 0; if (!again.Remove(s)) fresh++; size = Emit(packet, s, now); turn += (size + 40) / pace; }
                                else { wait = Math.Min(wait, Math.Max(1, turn - now)); paced = true; slept = now; }
                            }
                        }
                        if (size == 0 && now - lastSaid >= AliveMs) size = Emit(packet, -1, now);
                    }
                    if (writing && Fits()) { writing = false; Monitor.PulseAll(gate); }
                    if (size == 0) asleep = true;
                }
                if (size > 0) net.Send(to, packet, size); else wake.WaitOne((int)Util.Clamp(Math.Ceiling(wait), 1, 1000));
            }
        }

        double credit, turn;

        // El mas antiguo del que aun puede llegar noticia. El otro equipo olvida los anteriores.
        long Oldest() { long a = first >= 0 ? sent[first].Number : number; return lost.Count > 0 ? Math.Min(a, lost.Peek()) : a; }

        int Emit(byte[] p, long segment, double now)
        {
            int i = (int)(number & Mask), size = 17;
            p[0] = segment < 0 ? Ping : Data; Id(p, 1, other); Put(p, 9, number, 4); Put(p, 13, Oldest(), 4);
            if (segment >= 0)
            {
                Piece o = outgoing[segment & Mask];
                Put(p, 17, segment, 4); Buffer.BlockCopy(o.Data, 0, p, Head, o.Size); size = Head + o.Size;
                BytesSent += o.Size; if (segment < highest) BytesRepeated += o.Size; else highest = segment + 1;
            }
            if (flight == 0) { firstAt = now; deliveredAt = now; }
            Sent s = new Sent(); s.Number = number++; s.Segment = segment; s.Size = size; s.At = now; s.Prev = last; s.Next = -1;
            s.Delivered = delivered; s.DeliveredAt = deliveredAt; s.FirstAt = firstAt; s.Limited = limitedUntil > 0;
            if (last >= 0) sent[last].Next = i; else { first = i; probeFrom = now; }
            sent[i] = s; last = i; flight += size;
            if (segment >= 0) probeFrom = now;
            lastSaid = now;
            return size;
        }
        long highest;

        void Unlink(int i)
        {
            int p = sent[i].Prev, n = sent[i].Next;
            if (p >= 0) sent[p].Next = n; else first = n;
            if (n >= 0) sent[n].Prev = p; else last = p;
            flight -= sent[i].Size;
        }

        readonly long[] low = new long[MaxRanges + 1], high = new long[MaxRanges + 1];

        void Acknowledged(byte[] b, int size, double now)
        {
            if (size < 24) return;
            long largest = Expand(U32(b, 9), number), next = Expand(U32(b, 15), oldest); int count = b[21];
            if (largest >= number || next > written || count < 1 || count > MaxRanges || size < 22 + 4 * count) return;
            for (long i = 0, at = largest; i < count; i++)
            {
                high[i] = at - (i == 0 ? 0 : U16(b, 22 + 4 * (int)i)); low[i] = high[i] - U16(b, 24 + 4 * (int)i); at = low[i] - 1;
            }
            limit = Math.Max(limit, next + U16(b, 19));

            // Envios confirmados. Solo se miran los que estaban sin resolver.
            int range = count - 1, newest = -1, got = 0;
            for (int i = first; i >= 0 && sent[i].Number <= largest; )
            {
                int after = sent[i].Next; long n = sent[i].Number, s = sent[i].Segment;
                while (range > 0 && n > high[range]) range--;
                if ((n >= low[range] && n <= high[range]) || (s >= 0 && s < next))
                {
                    Unlink(i); got += sent[i].Size; Done(s);
                    if (n <= high[range] && n >= low[range]) newest = i;
                }
                i = after;
            }
            // Alguno que se dio por perdido solo llegaba tarde: hay que tener mas paciencia.
            while (lost.Count > 0 && (now - sent[lost.Peek() & Mask].At > Math.Max(200, 3 * srtt) || number - lost.Peek() > Ring / 2)) lost.Dequeue();
            foreach (long n in lost)
            {
                if (n > largest) continue;
                for (int i = 0; i < count; i++) if (n >= low[i] && n <= high[i])
                    {
                        long s = sent[n & Mask].Segment;
                        if (s < oldest || outgoing[s & Mask].Done) break;
                        Done(s); again.Remove(s); reorder = Math.Min(Ring / 8, Math.Max(reorder, (int)(largest - n) + 1));
                        break;
                    }
            }
            while (oldest < next) { Done(oldest); if (oldest < next) { again.Remove(oldest); oldest++; } }

            if (newest >= 0)
            {
                Sent s = sent[newest];
                if (s.Number > top) top = s.Number;
                if (s.Number == largest)
                {
                    double sample = Math.Max(0.05, now - s.At - Math.Min(U16(b, 13) / 10.0, 50));
                    if (srtt == 0) { srtt = sample; rttVar = sample / 2; } else { rttVar += (Math.Abs(srtt - sample) - rttVar) / 4; srtt += (sample - srtt) / 8; }
                    latest = sample;
                }
                probes = 0; probeFrom = now;
            }
            if (got > 0) { delivered += got; deliveredAt = now; if (limitedUntil > 0 && delivered > limitedUntil) limitedUntil = 0; }
            Lost(now);
            if (newest >= 0) Measure(sent[newest], now);
            Wake();
        }

        void Done(long segment)
        {
            if (segment < oldest || segment >= written) return;
            int i = (int)(segment & Mask);
            if (!outgoing[i].Done) { outgoing[i].Done = true; Free(outgoing[i].Data); outgoing[i].Data = null; again.Remove(segment); }
            while (oldest < fresh && outgoing[oldest & Mask].Done) oldest++;
        }

        // Se da por perdido lo que se envio antes que algo que ya ha llegado, si lo adelantan varios o ha pasado mas tiempo del normal.
        void Lost(double now)
        {
            lossAt = double.MaxValue;
            double patience = Math.Max(srtt, latest) * 1.25 + 1;
            for (int i = first; i >= 0 && sent[i].Number < top; )
            {
                int after = sent[i].Next; Sent s = sent[i];
                if (top - s.Number < reorder && now - s.At < patience) { lossAt = s.At + patience; break; }
                Drop(i);
                i = after;
            }
        }

        void Drop(int i)
        {
            Sent s = sent[i]; Unlink(i);
            lostNow += s.Size;
            if (s.Segment < 0) return;
            if (lost.Count < 1000) lost.Enqueue(s.Number);
            if (s.Segment >= oldest && !outgoing[s.Segment & Mask].Done) again.Add(s.Segment);
        }

        // ------------------------------------------------------------ a que ritmo

        // Al empezar se dobla el ritmo en cada vuelta hasta que se forma cola; se mide bien durante una vuelta mas, se deja que se
        // vacie, y desde ahi se tantea de vez en cuando si cabe mas.
        enum Mode { Start, Settle, Drain, Steady, Probe }
        static readonly double[] cycle = { 1.25, 0.75, 1, 1, 1, 1, 1, 1 };
        Mode mode = Mode.Start;
        const int First = 20;                  // paquetes que se envian antes de tener la primera respuesta
        long delivered, limitedUntil, roundEnd, lostNow, roundDelivered;
        double lowNow = double.MaxValue, lowBefore = double.MaxValue, queue, calmAt, rivalUntil; bool calm = true; // cola que se va formando
        double deliveredAt, firstAt, latest;
        readonly double[] best = new double[10]; // lo mas rapido que ha llegado en cada una de las ultimas vueltas
        int slot; bool measured;
        double bw, full; int still;            // caudal del tramo mas lento
        double minRtt = double.MaxValue, minAt, probeUntil, phaseAt; int phase;

        double Pace()
        {
            // Hasta que se vea el limite no se baja del ritmo inicial: cuando hay poco que enviar, lo medido es solo ese poco.
            if (mode == Mode.Start) return Math.Max(bw * 2.9, First * 1200 * 2.9 / Math.Max(20, srtt == 0 ? 60 : srtt));
            double gain = mode == Mode.Drain ? (queue > minRtt ? 0.2 : 0.35) : mode == Mode.Steady ? cycle[phase] : 1;
            // Si se esta formando cola y es nuestra, se afloja hasta que se vacie.
            if (mode == Mode.Steady && !calm && Clock.Ms > rivalUntil) gain = Math.Min(gain, queue > minRtt * 0.6 ? 0.5 : 0.8);
            return Math.Max(4, bw * gain);
        }

        int Window()
        {
            if (bw == 0) return First * 1200;
            double bdp = bw * Math.Max(minRtt, 1);
            // La wifi entrega los acuses a rafagas: se deja margen para unos milisegundos mas.
            double w = mode == Mode.Probe ? bdp / 2 + 4 * 1200 : bdp * (mode <= Mode.Settle ? 2.9 : 2) + Math.Min(bw * 12, 24 * 1200) + 4 * 1200;
            return (int)Math.Min(MaxFlight, mode == Mode.Start ? Math.Max(w, First * 1200) : w);
        }

        void Measure(Sent s, double now)
        {
            if (s.Delivered >= roundEnd)
            {
                // Una vuelta completa. Si se pierde mucho, el camino da menos de lo que se creia.
                long arrived = delivered - roundDelivered;
                bool heavy = lostNow > 8 * 1200 && lostNow * 8 > arrived + lostNow;
                if (heavy && mode > Mode.Settle && arrived > 0) { for (int i = 0; i < best.Length; i++) best[i] *= 0.85; bw *= 0.85; phase = 2; phaseAt = now; }
                if (mode == Mode.Start && measured)
                {
                    if (bw >= full * 1.25) { full = bw; still = 0; } else still++;
                    if (still >= 3) mode = Mode.Drain; else if (heavy) Settle(now);
                }
                samples = 0;
                roundEnd = delivered; roundDelivered = delivered; lostNow = 0; lowBefore = lowNow; lowNow = double.MaxValue;
                if (measured) { slot = (slot + 1) % best.Length; best[slot] = 0; measured = false; }
            }

            double span = Math.Max(now - s.DeliveredAt, s.At - s.FirstAt);
            firstAt = s.At;
            if (span >= Math.Min(1, minRtt * 0.5))
            {
                double rate = (delivered - s.Delivered) / span;
                if (!s.Limited || rate >= bw)
                {
                    measured = !s.Limited || measured;
                    if (rate > best[slot]) best[slot] = rate;
                    bw = 0; foreach (double b in best) if (b > bw) bw = b;
                }
            }

            // El tiempo de ida y vuelta sin colas. Si hace mucho que no se ve uno tan bueno, se deja vaciar el camino un momento.
            if (latest > 0)
            {
                if (latest <= minRtt) { minRtt = latest; minAt = now; }
                else if (latest < minRtt * 1.12 + 1) minAt = now;
                if (latest < lowNow) lowNow = latest;
                if (mode == Mode.Start && !s.Limited && ++samples >= 8 && lowNow > minRtt + Util.Clamp(minRtt / 8, 4, 16)) Settle(now);
                queue = Math.Min(lowNow, lowBefore) - minRtt; calm = queue <= Math.Max(3, Math.Max(minRtt * 0.1, rttVar * 0.5));
                // Se ha aflojado un buen rato y la cola sigue ahi: la llena otro, y cediendo siempre no quedaria sitio para esto.
                if (calm) calmAt = now; else if (now - calmAt > Math.Max(2500, 12 * srtt)) { rivalUntil = now + 4000; calmAt = now + 4000; }
            }
            if (mode == Mode.Settle && now > settled) mode = Mode.Drain;
            if (mode == Mode.Drain && flight <= bw * minRtt + Math.Min(bw * 10, 12 * 1200) + 2 * 1200) { mode = Mode.Steady; phase = 2; phaseAt = now; }
            if (mode == Mode.Steady && now - phaseAt > Math.Max(minRtt, 4))
            {
                phase = (phase + 1) % cycle.Length; phaseAt = now;
                // Si dos tanteos seguidos han dado mas de si, el limite esta lejos de lo que se creia: se vuelve a subir doblando.
                if (phase == 3) { grew = calm && bw > probed * 1.15 ? grew + 1 : 0; probed = bw; if (grew == 2) { mode = Mode.Start; full = bw; still = 0; grew = 0; samples = 0; } }
            }
            if (mode == Mode.Probe) { if (now > probeUntil) { minAt = now; mode = Mode.Steady; phase = 2; phaseAt = now; } }
            else if (mode == Mode.Steady && now - minAt > 10000) { mode = Mode.Probe; probeUntil = now + Math.Max(150, 1.5 * minRtt); minRtt = latest; }
        }

        void Settle(double now) { mode = Mode.Settle; settled = now + latest; }
        double settled, probed; int samples, grew;

        // Varias preguntas seguidas sin respuesta: el camino ha cambiado o se ha cortado. Se vuelve a empezar despacio.
        void Collapse()
        {
            while (first >= 0) Drop(first);
            mode = Mode.Start; bw = 0; full = 0; still = 0; minRtt = double.MaxValue; Array.Clear(best, 0, best.Length); measured = false;
        }

        // ------------------------------------------------------------ lo que se recibe

        readonly Piece[] incoming = new Piece[Capacity];
        long wanted, reading; int readAt;      // primer trozo que falta y el que se esta leyendo
        readonly List<long> ranges = new List<long>(); // envios recibidos, en parejas primero-ultimo, de menor a mayor
        double ackDue = double.MaxValue, topAt; int unacked; bool full0;

        /// <summary>Lee lo que haya, esperando si no hay nada. 0 si el otro equipo ha terminado, -1 si se ha cortado.</summary>
        public int Read(byte[] buffer, int offset, int count)
        {
            lock (gate)
            {
                while (!closed && reading == wanted) { readers = true; Monitor.Wait(gate); }
                if (reading == wanted) return -1;
                int done = 0;
                while (done < count && reading < wanted)
                {
                    int i = (int)(reading % Capacity); Piece p = incoming[i];
                    if (p.Size == 0) return done; // el fin se queda ahi: la proxima lectura vuelve a encontrarlo
                    int n = Math.Min(count - done, p.Size - readAt);
                    Buffer.BlockCopy(p.Data, readAt, buffer, offset + done, n); done += n; readAt += n;
                    if (readAt == p.Size) { Free(p.Data); incoming[i] = new Piece(); reading++; readAt = 0; }
                }
                // Estaba lleno y vuelve a caber: se avisa sin esperar.
                if (full0 && Room() > Capacity / 4) { full0 = false; ackDue = 0; Wake(); }
                return done;
            }
        }

        int Room() { return (int)(Capacity - 1 - (wanted - reading)); }

        /// <summary>Atiende un datagrama de esta conexion.</summary>
        public void Receive(byte[] b, int size)
        {
            byte[] reply = null; int length = 0;
            lock (gate)
            {
                if (closed) return;
                double now = Clock.Ms; lastHeard = now;
                if (b[0] == End) { Shut(); return; }
                if (b[0] == Ack) { Acknowledged(b, size, now); return; }
                if (size < 17 || (b[0] == Data && size < Head)) return;
                long n = Expand(U32(b, 9), ranges.Count == 0 ? 1 : ranges[ranges.Count - 1]);
                bool ordered = Note(n, Expand(U32(b, 13), n), now);
                if (b[0] == Data)
                {
                    long s = Expand(U32(b, 17), wanted); int i = (int)(s % Capacity);
                    if (s >= wanted && s - reading < Capacity && incoming[i].Data == null)
                    {
                        incoming[i].Data = Rent(); incoming[i].Size = size - Head; Buffer.BlockCopy(b, Head, incoming[i].Data, 0, size - Head);
                        if (s == wanted) { while (wanted - reading < Capacity && incoming[wanted % Capacity].Data != null) wanted++; if (readers) { readers = false; Monitor.PulseAll(gate); } }
                    }
                    else ordered = false;
                }
                // Se contesta a uno de cada dos (o de cada ocho si van muy seguidos), y enseguida si falta algo.
                if (++unacked >= (arriving > 6 ? 8 : 2) || !ordered || b[0] == Ping) { reply = scratch ?? (scratch = new byte[22 + 4 * MaxRanges]); length = Acknowledge(reply, now); lastSaid = now; }
                else if (ackDue == double.MaxValue) { ackDue = now + AckMs; Wake(); }
            }
            if (length > 0) net.Send(to, reply, length);
        }
        byte[] scratch;
        double arriving, windowAt; int inWindow; // paquetes por milisegundo

        // Apunta un envio recibido. Falso si falta alguno anterior o estaba repetido.
        bool Note(long n, long floor, double now)
        {
            inWindow++;
            if (now - windowAt > 20) { arriving = inWindow / (now - windowAt); windowAt = now; inWindow = 0; }
            while (ranges.Count > 2 && ranges[1] < floor) ranges.RemoveRange(0, 2);
            if (ranges.Count == 0) { ranges.Add(n); ranges.Add(n); topAt = now; return true; }
            int last = ranges.Count - 1;
            if (n == ranges[last] + 1) { ranges[last] = n; topAt = now; return last == 1; }
            if (n > ranges[last]) { ranges.Add(n); ranges.Add(n); topAt = now; if (ranges.Count > 2 * 400) ranges.RemoveRange(0, 2); return false; }
            for (int i = last - 1; i >= 0; i -= 2)
            {
                if (n > ranges[i + 1] + 1) { ranges.Insert(i + 2, n); ranges.Insert(i + 2, n); return false; }
                if (n == ranges[i + 1] + 1) { ranges[i + 1] = n; if (i + 2 < ranges.Count && ranges[i + 2] == n + 1) ranges.RemoveRange(i + 1, 2); return false; }
                if (n >= ranges[i]) return false;
                if (n == ranges[i] - 1) { ranges[i] = n; if (i > 0 && ranges[i - 1] == n - 1) ranges.RemoveRange(i - 1, 2); return false; }
            }
            ranges.Insert(0, n); ranges.Insert(0, n);
            return false;
        }

        int Acknowledge(byte[] p, double now)
        {
            ackDue = double.MaxValue; unacked = 0;
            int c = Math.Min(MaxRanges, ranges.Count / 2), room = Room();
            if (c == 0) return 0;
            if (room < 256) full0 = true;
            p[0] = Ack; Id(p, 1, other); Put(p, 9, ranges[ranges.Count - 1], 4); Put(p, 13, (long)Math.Min(65535, (now - topAt) * 10), 2);
            Put(p, 15, wanted, 4); Put(p, 19, room, 2); p[21] = (byte)c;
            for (int i = 0, k = ranges.Count - 2; i < c; i++, k -= 2)
            {
                Put(p, 22 + 4 * i, i == 0 ? 0 : Math.Min(65535, ranges[k + 2] - ranges[k + 1] - 1), 2);
                Put(p, 24 + 4 * i, Math.Min(65535, ranges[k + 1] - ranges[k]), 2);
            }
            return 22 + 4 * c;
        }

        // ------------------------------------------------------------ fin

        /// <summary>Todo lo escrito ha llegado.</summary>
        public bool Flushed { get { lock (gate) return oldest == written; } }

        void Shut()
        {
            if (closed) return;
            closed = true; Wake(); Monitor.PulseAll(gate);
            ThreadPool.QueueUserWorkItem(delegate { Action f = Finished; if (f != null) f(); });
        }

        public void Dispose()
        {
            lock (gate) { if (closed) return; Shut(); }
            var p = new byte[9]; p[0] = End; Id(p, 1, other);
            for (int i = 0; i < 3; i++) net.Send(to, p, 9);
        }

        /// <summary>
        /// La une a un extremo de una conexion local y devuelve el otro, para usarla como cualquier conexion de red. Memorias
        /// pequenas: lo que espera turno debe esperar en el canal.
        /// </summary>
        public Socket Bridge()
        {
            Socket near = null, far = null;
            using (var l = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                l.ExclusiveAddressUse = true; l.ReceiveBufferSize = 32 * 1024; l.Bind(new IPEndPoint(IPAddress.Loopback, 0)); l.Listen(4);
                near = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                near.SendBufferSize = 16 * 1024; near.Connect(l.LocalEndPoint);
                while (far == null)
                {
                    far = l.Accept();
                    if (!far.RemoteEndPoint.Equals(near.LocalEndPoint)) { far.Close(); far = null; } // otro programa de este equipo
                }
            }
            near.NoDelay = true; Bridge(far);
            return near;
        }

        /// <summary>La une a una conexion local que ya existe, y las dos acaban juntas.</summary>
        public void Bridge(Socket f)
        {
            f.NoDelay = true; int ends = 0;
            Action end = delegate { if (Interlocked.Increment(ref ends) == 2) { double t = Clock.Ms; while (!Flushed && !Closed && Clock.Ms - t < 5000) Thread.Sleep(10); Dispose(); f.Close(); } };
            Util.Start("Enlace sube", ThreadPriority.AboveNormal, delegate
            {
                var b = new byte[32 * 1024];
                try { int n; while ((n = f.Receive(b)) > 0) if (!Write(b, 0, n)) break; Finish(); }
                catch (SocketException) { Dispose(); }
                catch (ObjectDisposedException) { Dispose(); }
                end();
            });
            Util.Start("Enlace baja", ThreadPriority.AboveNormal, delegate
            {
                var b = new byte[64 * 1024]; int n;
                try
                {
                    while ((n = Read(b, 0, b.Length)) > 0) for (int at = 0; at < n; ) at += f.Send(b, at, n - at, SocketFlags.None);
                    if (n == 0) f.Shutdown(SocketShutdown.Send);
                    else { f.LingerState = new LingerOption(true, 0); f.Close(); } // se ha cortado: que quien la usa lo note ya
                }
                catch (SocketException) { Dispose(); f.Close(); }
                catch (ObjectDisposedException) { Dispose(); }
                end();
            });
        }
    }
}
