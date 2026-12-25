// Ritmo de envio: cuanto cabe en la conexion y con que calidad codificar cada fotograma.
//
// La idea es no formar cola nunca. El visor confirma cada fotograma; con esas confirmaciones se mide la conexion
// y se limita lo que hay en vuelo. Si un cambio es demasiado grande para la conexion, sale primero mas ligero
// y se afina en los fotogramas siguientes, en vez de llegar tarde.
using System;
using System.Collections.Generic;
using System.Threading;
using Puente.Net;

namespace Puente.Host
{
    /// <summary>Mide retardo y caudal reales a partir de las confirmaciones del visor.</summary>
    public sealed class LinkMeter
    {
        sealed class Item { public uint Seq; public int Size; public bool Frame; public double At = -1; }

        const double MaxRate = 125000; // bytes/ms = 1 Gb/s
        readonly object gate = new object();
        readonly Queue<Item> flying = new Queue<Item>();
        double rttNow = double.MaxValue, rttBefore = double.MaxValue, rttSwap;
        double sumBytes, sumMs, lastSample, lastArrival;
        long bytes;
        int frames;

        /// <summary>Retardo de ida y vuelta minimo reciente, en ms.</summary>
        public double Rtt { get { lock (gate) return RttLocked(); } }
        double RttLocked() { double r = Math.Min(rttNow, rttBefore); return r == double.MaxValue ? 40 : r; }

        /// <summary>Retardo que mide el visor con sus avisos periodicos, que no esperan detras del video.</summary>
        public void Observe(double rtt) { if (rtt >= 0) lock (gate) Sample(rtt, Clock.Ms); }

        void Sample(double rtt, double now)
        {
            if (now - rttSwap > 15000) { rttBefore = rttNow; rttNow = double.MaxValue; rttSwap = now; }
            rttNow = Math.Min(rttNow, Math.Max(0.1, rtt));
        }

        /// <summary>Verdadero cuando ya hay medidas de caudal suficientes.</summary>
        public bool Known { get { lock (gate) return sumBytes > 30000; } }

        /// <summary>Caudal en bytes por milisegundo.</summary>
        public double Rate { get { lock (gate) return RateLocked(Clock.Ms); } }

        double RateLocked(double now)
        {
            // Sin medidas todavia: optimista en red local, prudente si el retardo delata Internet.
            double rate = sumBytes > 30000 ? sumBytes / Math.Max(sumMs, sumBytes / MaxRate) : RttLocked() < 8 ? 12500 : 900;
            // Si lo que hay en vuelo tarda mas de lo previsto, la conexion acaba de empeorar: no esperar a confirmarlo.
            if (flying.Count > 0 && flying.Peek().At > 0)
            {
                double waiting = now - Math.Max(lastArrival, flying.Peek().At + RttLocked());
                if (waiting > 30) rate = Math.Min(rate, Math.Max(flying.Peek().Size / waiting, rate / 8));
            }
            return Util.Clamp(rate, 8, MaxRate);
        }

        public int InFlight { get { lock (gate) return flying.Count; } }

        /// <summary>frame: el mensaje lleva un cambio de la pantalla y cuenta para el limite de fotogramas en vuelo.</summary>
        public void Queued(uint seq, int size, bool frame)
        {
            var i = new Item(); i.Seq = seq; i.Size = size; i.Frame = frame;
            lock (gate) { flying.Enqueue(i); bytes += size; if (frame) frames++; }
        }

        /// <summary>El mensaje empieza a salir a la red.</summary>
        public void Started(uint seq)
        {
            double now = Clock.Ms;
            lock (gate) foreach (Item i in flying) if (i.Seq == seq) { i.At = now; break; }
        }

        /// <summary>El visor confirma hasta seq y dice cuanto tiempo tardo en procesarlo.</summary>
        public void Acked(uint seq, double heldMs)
        {
            double arrival = Clock.Ms - heldMs;
            lock (gate)
            {
                while (flying.Count > 0 && (int)(flying.Peek().Seq - seq) <= 0)
                {
                    Item i = flying.Dequeue();
                    bytes -= i.Size;
                    if (i.Frame) frames--;
                    if (i.At < 0) continue;
                    double trip = arrival - i.At;
                    // Un mensaje grande tarda sobre todo en caber, no en viajar: no sirve para medir el retardo.
                    if (i.Size < 3000 && trip >= 0) Sample(trip, arrival);
                    double service = arrival - Math.Max(lastArrival, i.At + RttLocked());
                    lastArrival = Math.Max(lastArrival, arrival);
                    if (i.Size < 6000) continue; // los pequenos miden el retardo, no el caudal
                    double decay = Math.Pow(0.5, Math.Max(0, arrival - lastSample) / 1500);
                    lastSample = arrival;
                    sumBytes = sumBytes * decay + i.Size;
                    sumMs = sumMs * decay + Math.Max(service, i.Size / MaxRate);
                }
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>Hay sitio para otro fotograma: ni mas de los que caben en el retardo ni mas bytes de los que admite.</summary>
        public bool HasRoom(double intervalMs)
        {
            lock (gate)
            {
                if (flying.Count == 0) return true;
                double rtt = RttLocked();
                return frames < (int)Math.Ceiling(rtt / intervalMs) + 2 && bytes < RateLocked(Clock.Ms) * (rtt + 35);
            }
        }

        /// <summary>Para archivos: llena la conexion sin que lo demas tenga que esperar mas de unas centesimas de segundo.</summary>
        public bool HasRoomFor(int size)
        {
            lock (gate) return flying.Count < 2 || bytes + size < Math.Min(32 << 20, RateLocked(Clock.Ms) * (RttLocked() + 30));
        }


        public void Wait(int ms) { lock (gate) Monitor.Wait(gate, ms); }
        public void Wake() { lock (gate) Monitor.PulseAll(gate); }
    }

    /// <summary>
    /// Elige la calidad (QP) de cada fotograma para que quepa en la conexion. Lleva la cuenta de lo que el codificador
    /// tiene todavia con poca calidad, porque bajar el QP de un fotograma obliga a rehacer tambien esa parte.
    /// </summary>
    public sealed class QualityControl
    {
        const int Limit = 51, MotionLimit = 46;
        const double PerHalving = 12;   // subir 12 de QP deja el texto en la mitad de bytes (medido)
        const double Prior = 0.2;       // bytes por pixel con QP 20 de una pantalla llena de texto (medido: 0,12 a 0,26)
        readonly object gate = new object();
        double credit, last;            // bytes que se pueden gastar ahora
        double cost = Prior;            // bytes por pixel cambiado con QP 20, segun lo ultimo codificado
        double area, lastChange;        // tamano habitual de los cambios y momento del ultimo
        double rough; int roughQp;      // parte con poca calidad: bytes que ocuparia con QP 20, y su QP actual
        double oldArea, oldChange, oldRough; int oldQp;
        public QualityMode Mode;
        /// <summary>Pixeles del fotograma completo.</summary>
        public double Total = 1;

        /// <summary>QP a partir del cual ya no merece la pena gastar mas.</summary>
        public int Best { get { return Mode == QualityMode.Best ? 17 : Mode == QualityMode.Light ? 28 : 20; } }
        int Good { get { return Best + 4; } }

        static double Scale(int qp) { return Math.Pow(2, (20 - qp) / PerHalving); }

        // Contenido nuevo tras una pausa, o un cambio mucho mayor que los anteriores: se supone denso.
        bool Fresh(double changed, double now) { return now - lastChange > 300 || changed > 3 * area; }
        double Weight(double changed, double now) { return changed * (Fresh(changed, now) ? Math.Max(cost, Prior) : cost); }
        double Extra(int qp) { return rough > 0 && qp < roughQp ? rough * (Scale(qp) - Scale(roughQp)) * 1.5 : 0; }

        // Un cambio aislado puede ocupar 90 ms de conexion; con movimiento continuo, lo que toca a cada fotograma.
        void Earn(double now, double rate)
        {
            double share = Mode == QualityMode.Light ? 0.5 : 0.85;
            // Si se esta eligiendo otro fotograma es que casi todo lo anterior ya ha llegado: la deuda no se arrastra.
            credit = Math.Min(rate * 90, Math.Max(credit, -rate * 35) + (now - last) * rate * share);
            last = now;
        }

        /// <summary>Bytes que se pueden enviar ahora mismo sin retrasar lo siguiente.</summary>
        public double Available(double now, double rate) { lock (gate) { Earn(now, rate); return credit; } }
        public void Spend(double bytes) { lock (gate) credit -= bytes; }

        public int Choose(double changed, bool key, double now, double rate, double intervalMs)
        {
            lock (gate)
            {
                Earn(now, rate);
                double budget = Math.Max(credit, rate * intervalMs * 0.5), weight = Weight(changed, now);
                int limit = key || Fresh(changed, now) ? Limit : MotionLimit;
                for (int qp = Best; qp < limit; qp++) if (weight * Scale(qp) + (key ? 0 : Extra(qp)) <= budget) return qp;
                return limit;
            }
        }

        /// <summary>Anota un fotograma entregado al codificador. Devuelve su peso estimado con QP 20.</summary>
        public double Sent(double changed, bool key, int qp, double now, out double extra)
        {
            lock (gate)
            {
                oldArea = area; oldChange = lastChange; oldRough = rough; oldQp = roughQp;
                double weight = Weight(changed, now);
                extra = key ? 0 : Extra(qp);
                if (key || qp <= Good) rough = 0;
                rough *= 1 - Math.Min(1, changed / Total); // lo que cambia sustituye a lo que habia
                if (qp > Good)
                {
                    if (rough > 0 && qp > roughQp && weight > 0) roughQp = (int)Math.Ceiling((roughQp * rough + qp * weight) / (rough + weight));
                    else if (rough == 0 || qp < roughQp) roughQp = qp;
                    rough += weight;
                }
                if (changed > 0)
                {
                    area = Fresh(changed, now) ? changed : area + (changed - area) * 0.3;
                    lastChange = now;
                }
                return weight;
            }
        }

        /// <summary>El codificador no ha admitido el fotograma que se acaba de anotar.</summary>
        public void Undo() { lock (gate) { area = oldArea; lastChange = oldChange; rough = oldRough; roughQp = oldQp; } }

        /// <summary>Resultado real de un fotograma: corrige la estimacion.</summary>
        public void Encoded(int size, int qp, double changed, double weight, double extra)
        {
            lock (gate)
            {
                credit -= size;
                if (changed < 20000) return;
                double real = Math.Max(size * 0.3, size - extra) / Scale(qp), c = real / changed;
                if (rough > 0 && qp > Good) rough = Math.Max(0, rough + real - weight);
                cost = Util.Clamp(cost + (c - cost) * (c > cost ? 0.6 : 0.25), 0.003, 1.2);
            }
        }

        // ------------------------------------------------------------ afinado en calma

        public int RoughQp { get { lock (gate) return rough > 0 ? roughQp : Best; } }

        /// <summary>Bytes que costaria dejar bien por video lo que salio ligero.</summary>
        public double RefineCost { get { lock (gate) return Extra(Good); } }

        /// <summary>El mejor QP al que se puede llegar gastando como mucho esos bytes.</summary>
        public int RefineQp(double bytes)
        {
            lock (gate)
            {
                for (int qp = Best; qp < roughQp; qp++) if (Extra(qp) <= bytes) return qp;
                return roughQp;
            }
        }
    }
}