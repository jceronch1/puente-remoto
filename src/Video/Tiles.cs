// Baldosas de 64x64: que partes de la imagen del visor son ya identicas a la pantalla remota y cuales no.
//
// El video es con perdida (y con la mitad de resolucion de color), asi que el texto nunca queda perfecto.
// Por eso, lo que lleva un rato quieto se envia ademas sin perdida. Cada fotograma de video dice que baldosas
// hay que tomar de el; las demas conservan en el visor sus pixeles exactos.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace Puente.Video
{
    public struct TileRect { public int X, Y, Width, Height; }

    public sealed class TileMap
    {
        public const int Size = 64;
        public readonly int Width, Height, Columns, Rows, Count;
        const float Hot = 4; // hacia un cambio cada 80 ms: ya es movimiento, no escritura
        readonly double[] changedAt;
        readonly float[] heat;
        readonly bool[] exact, waiting, moving;
        readonly object gate = new object();
        readonly List<int> taken = new List<int>();
        int cursor, inexact, waitingCount;

        public TileMap(int width, int height)
        {
            Width = width; Height = height;
            Columns = (width + Size - 1) / Size; Rows = (height + Size - 1) / Size;
            Count = Columns * Rows;
            changedAt = new double[Count];
            heat = new float[Count];
            exact = new bool[Count]; waiting = new bool[Count]; moving = new bool[Count];
            inexact = Count;
        }

        public int Inexact { get { lock (gate) return inexact; } }
        /// <summary>Baldosas cambiadas que aun no se han enviado de ninguna forma.</summary>
        public int Waiting { get { lock (gate) return waitingCount; } }

        /// <summary>Marca como cambiadas las baldosas indicadas (un bit por baldosa).</summary>
        public void Changed(uint[] bits, double now)
        {
            lock (gate)
                for (int i = 0; i < Count; i++)
                    if ((bits[i >> 5] & (1u << (i & 31))) != 0)
                    {
                        heat[i] = (float)(heat[i] * Math.Exp((changedAt[i] - now) / 300) + 1);
                        changedAt[i] = now;
                        if (!waiting[i]) { waiting[i] = true; waitingCount++; }
                        if (exact[i]) { exact[i] = false; inexact++; }
                    }
        }

        /// <summary>Olvida todo lo exacto: el visor empieza de cero.</summary>
        public void Reset(double now)
        {
            lock (gate)
            {
                for (int i = 0; i < Count; i++) { exact[i] = false; waiting[i] = true; changedAt[i] = now; heat[i] = 0; }
                inexact = waitingCount = Count; cursor = 0;
            }
        }

        /// <summary>Todo lo pendiente va en un fotograma de video.</summary>
        public void Sent() { lock (gate) { Array.Clear(waiting, 0, Count); waitingCount = 0; } }

        /// <summary>
        /// Cambios pequenos y sueltos (escribir, un boton, el cursor de texto): si no pasan de maxTiles, los entrega para
        /// enviarlos ya sin perdida. Lo que esta en movimiento continuo se deja para el video.
        /// </summary>
        public List<TileRect> TakeCold(int maxTiles)
        {
            var list = new List<TileRect>();
            lock (gate)
            {
                if (waitingCount == 0) return list;
                int cold = waitingCount - FindMoving();
                if (cold == 0 || cold > maxTiles) return list;
                for (int i = 0; i < Count; i++)
                    if (waiting[i] && !moving[i])
                    {
                        waiting[i] = false; waitingCount--;
                        if (!exact[i]) { exact[i] = true; inexact--; }
                        Add(list, i);
                    }
            }
            return list;
        }

        /// <summary>Hasta maxTiles baldosas cambiadas, se muevan o no, por turno: sin video, todo va por aqui.</summary>
        public List<TileRect> TakeWaiting(int maxTiles)
        {
            var list = new List<TileRect>();
            lock (gate)
                for (int n = 0; n < Count && maxTiles > 0 && waitingCount > 0; n++)
                {
                    int i = cursor;
                    cursor = cursor + 1 == Count ? 0 : cursor + 1;
                    if (!waiting[i]) continue;
                    waiting[i] = false; waitingCount--; maxTiles--;
                    if (!exact[i]) { exact[i] = true; inexact--; }
                    Add(list, i);
                }
            return list;
        }

        // Lo que cambia sin parar, junto con todo lo que ha cambiado a la vez y lo toca: una ventana que se arrastra
        // debe ir entera en el mismo fotograma, tambien el borde que avanza. Devuelve cuantas baldosas son.
        int FindMoving()
        {
            Array.Clear(moving, 0, Count);
            taken.Clear();
            for (int i = 0; i < Count; i++) if (waiting[i] && heat[i] >= Hot) { moving[i] = true; taken.Add(i); }
            for (int n = 0; n < taken.Count; n++)
            {
                int cx = taken[n] % Columns, cy = taken[n] / Columns;
                for (int y = Math.Max(0, cy - 1); y <= Math.Min(Rows - 1, cy + 1); y++)
                    for (int x = Math.Max(0, cx - 1); x <= Math.Min(Columns - 1, cx + 1); x++)
                    {
                        int i = y * Columns + x;
                        if (waiting[i] && !moving[i]) { moving[i] = true; taken.Add(i); }
                    }
            }
            return taken.Count;
        }

        void Add(List<TileRect> list, int i)
        {
            var t = new TileRect();
            t.X = i % Columns * Size; t.Y = i / Columns * Size;
            t.Width = Math.Min(Size, Width - t.X); t.Height = Math.Min(Size, Height - t.Y);
            if (list.Count > 0)
            {
                TileRect p = list[list.Count - 1];
                if (p.Y == t.Y && p.X + p.Width == t.X && p.Width < 1024) { p.Width += t.Width; list[list.Count - 1] = p; return; }
            }
            list.Add(t);
        }

        /// <summary>Escribe que baldosas deben tomarse del video: 0 = todas, 1 = lista de tramos alternos.</summary>
        public void WriteMask(Packet w)
        {
            lock (gate)
            {
                if (inexact == Count) { w.U16(0); return; }
                var runs = new List<ushort>();
                bool state = true; // el primer tramo es "tomar del video"
                int run = 0;
                for (int i = 0; i < Count; i++)
                {
                    if (exact[i] == state) { runs.Add((ushort)run); run = 0; state = !state; }
                    run++;
                    if (run == ushort.MaxValue) { runs.Add((ushort)run); runs.Add(0); run = 0; }
                }
                runs.Add((ushort)run);
                w.U16(runs.Count);
                for (int i = 0; i < runs.Count; i++) w.U16(runs[i]);
            }
        }

        /// <summary>Lee la mascara: 1 = tomar del video, 0 = conservar.</summary>
        public static void ReadMask(Reader r, byte[] mask, int count)
        {
            int runs = r.U16();
            if (runs == 0) { for (int i = 0; i < count; i++) mask[i] = 1; return; }
            int at = 0;
            byte value = 1;
            for (int k = 0; k < runs; k++)
            {
                int n = r.U16();
                if (at + n > count) throw new InvalidDataException("Máscara de vídeo no válida");
                for (int i = 0; i < n; i++) mask[at++] = value;
                value ^= 1;
            }
            while (at < count) mask[at++] = 1;
        }

        /// <summary>
        /// Elige las siguientes baldosas quietas desde hace minAgeMs, agrupadas en tramos horizontales,
        /// y las da por enviadas.
        /// </summary>
        public List<TileRect> TakeStill(double now, double minAgeMs, int maxTiles)
        {
            var list = new List<TileRect>();
            lock (gate)
            {
                if (inexact == 0) return list;
                int taken = 0;
                for (int n = 0; n < Count && taken < maxTiles; n++)
                {
                    int i = cursor;
                    cursor = cursor + 1 == Count ? 0 : cursor + 1;
                    if (exact[i] || now - changedAt[i] < minAgeMs) continue;
                    exact[i] = true; inexact--; taken++;
                    if (waiting[i]) { waiting[i] = false; waitingCount--; }
                    Add(list, i);
                }
            }
            return list;
        }

        /// <summary>Tiempo que falta para que alguna baldosa pendiente cumpla la edad minima; -1 si no queda ninguna.</summary>
        public double NextStillIn(double now, double minAgeMs)
        {
            lock (gate)
            {
                if (inexact == 0) return -1;
                double best = double.MaxValue;
                for (int i = 0; i < Count; i++)
                    if (!exact[i]) best = Math.Min(best, changedAt[i] + minAgeMs - now);
                return Math.Max(0, best);
            }
        }
    }

    /// <summary>Compresion sin perdida de rectangulos BGRA: prediccion por filas (como PNG) y Deflate rapido.</summary>
    public static unsafe class ExactCodec
    {
        /// <summary>Filtra un rectangulo BGRA y anade el resultado (RGB) a output.</summary>
        public static void Filter(byte* src, int pitch, int width, int height, byte[] row, Stream output)
        {
            int n = width * 3;
            if (row.Length < n + 1) throw new ArgumentException("row");
            fixed (byte* r = row)
                for (int y = 0; y < height; y++)
                {
                    byte* c = src + y * pitch;
                    byte* up = y > 0 ? c - pitch : null;
                    int mode = Choose(c, up, width);
                    r[0] = (byte)mode;
                    byte* d = r + 1;
                    if (mode == 0)
                        for (int x = 0; x < width; x++, c += 4, d += 3) { d[0] = c[0]; d[1] = c[1]; d[2] = c[2]; }
                    else if (mode == 1)
                    {
                        d[0] = c[0]; d[1] = c[1]; d[2] = c[2]; c += 4; d += 3;
                        for (int x = 1; x < width; x++, c += 4, d += 3) { d[0] = (byte)(c[0] - c[-4]); d[1] = (byte)(c[1] - c[-3]); d[2] = (byte)(c[2] - c[-2]); }
                    }
                    else
                        for (int x = 0; x < width; x++, c += 4, up += 4, d += 3) { d[0] = (byte)(c[0] - up[0]); d[1] = (byte)(c[1] - up[1]); d[2] = (byte)(c[2] - up[2]); }
                    output.Write(row, 0, n + 1);
                }
        }

        // Estima con una muestra del canal verde que prediccion deja los restos mas pequenos.
        static int Choose(byte* c, byte* up, int width)
        {
            int none = 0, left = 0, above = 0;
            for (int x = 1; x < width; x += 3)
            {
                byte* q = c + x * 4 + 1;
                int v = q[0];
                none += v < 128 ? v : 256 - v;
                left += Math.Abs(v - q[-4]);
                if (up != null) above += Math.Abs(v - up[x * 4 + 1]);
            }
            if (up != null && above <= left) return above <= none ? 2 : 0;
            return left <= none ? 1 : 0;
        }

        /// <summary>Deshace el filtro y deja el rectangulo en BGRA opaco.</summary>
        public static void Unfilter(Stream input, byte* dst, int pitch, int width, int height, byte[] row)
        {
            int n = width * 3 + 1;
            fixed (byte* r = row)
                for (int y = 0; y < height; y++)
                {
                    int got = 0;
                    while (got < n)
                    {
                        int k = input.Read(row, got, n - got);
                        if (k <= 0) throw new InvalidDataException("Imagen exacta incompleta");
                        got += k;
                    }
                    byte* c = dst + y * pitch;
                    byte* s = r + 1;
                    int mode = r[0];
                    if (mode == 0)
                        for (int x = 0; x < width; x++, c += 4, s += 3) { c[0] = s[0]; c[1] = s[1]; c[2] = s[2]; c[3] = 255; }
                    else if (mode == 1)
                    {
                        c[0] = s[0]; c[1] = s[1]; c[2] = s[2]; c[3] = 255; c += 4; s += 3;
                        for (int x = 1; x < width; x++, c += 4, s += 3) { c[0] = (byte)(s[0] + c[-4]); c[1] = (byte)(s[1] + c[-3]); c[2] = (byte)(s[2] + c[-2]); c[3] = 255; }
                    }
                    else if (mode == 2 && y > 0)
                    {
                        byte* up = c - pitch;
                        for (int x = 0; x < width; x++, c += 4, up += 4, s += 3) { c[0] = (byte)(s[0] + up[0]); c[1] = (byte)(s[1] + up[1]); c[2] = (byte)(s[2] + up[2]); c[3] = 255; }
                    }
                    else throw new InvalidDataException("Filtro de imagen no válido");
                }
        }
    }
}
