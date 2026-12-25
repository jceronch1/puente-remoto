// Banco de pruebas del motor de video: mide tiempos, tamano y fidelidad de la imagen de extremo a extremo.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Native;
using Puente.Video;

namespace Puente.Pruebas
{
    static unsafe class PruebaVideo
    {
        sealed class Encoded { public long Time; public bool Key; public byte[] Data; public int Length; public double At; }

        /// <summary>Extremo visor: decodifica en otro dispositivo grafico, como si fuera otro equipo.</summary>
        sealed class Receiver : IDisposable
        {
            public readonly Gpu Gpu;
            public readonly Renderer Renderer;
            MfDecoder decoder;
            readonly int sw, sh;
            readonly byte[] mask;
            readonly byte[] row = new byte[4096 * 3 + 1];
            readonly byte[] tile = new byte[1088 * 64 * 4];
            public readonly List<double> DecodeMs = new List<double>();
            public int Frames;

            public Receiver(ScreenPipeline p, bool hardware)
            {
                Gpu = Gpu.CreateBest();
                Renderer = new Renderer(Gpu, IntPtr.Zero, 0, 0);
                Renderer.SetDesktop(p.Width, p.Height);
                sw = p.StreamWidth; sh = p.StreamHeight;
                mask = new byte[p.Tiles.Count];
                decoder = MfDecoder.Create(Gpu, p.Codec, sw, sh, hardware, Draw);
            }
            public bool Hardware { get { return decoder.Hardware; } }

            void Draw(ref DecodedFrame f) { Renderer.DrawVideo(ref f, sw, sh); Frames++; }

            public void Video(Encoded e, TileMap tiles)
            {
                using (var pk = new Packet(256)) { tiles.WriteMask(pk); TileMap.ReadMask(new Reader(pk.Data, 0, pk.Size), mask, mask.Length); }
                Renderer.SetMask(mask);
                double t = Clock.Ms;
                decoder.Decode(e.Data, 0, e.Length, e.Time);
                DecodeMs.Add(Clock.Ms - t);
                Pool.Return(e.Data);
            }

            public void Exact(MemoryStream ms)
            {
                ms.Position = 0;
                var r = new BinaryReader(ms);
                var rects = new TileRect[r.ReadUInt16()];
                for (int i = 0; i < rects.Length; i++) { rects[i].X = r.ReadUInt16(); rects[i].Y = r.ReadUInt16(); rects[i].Width = r.ReadUInt16(); rects[i].Height = r.ReadUInt16(); }
                using (var z = new DeflateStream(ms, CompressionMode.Decompress, true))
                    fixed (byte* p = tile)
                        foreach (TileRect q in rects)
                        {
                            ExactCodec.Unfilter(z, p, q.Width * 4, q.Width, q.Height, row);
                            Renderer.DrawExact(q.X, q.Y, q.Width, q.Height, (IntPtr)p, q.Width * 4);
                        }
            }

            public void Dispose() { decoder.Dispose(); Renderer.Dispose(); Gpu.Dispose(); }
        }

        public static double Psnr(byte[] a, byte[] b)
        {
            double sum = 0; long n = 0;
            for (int i = 0; i < a.Length; i++) { if ((i & 3) == 3) continue; int d = a[i] - b[i]; sum += d * d; n++; }
            return sum == 0 ? double.PositiveInfinity : 10 * Math.Log10(255.0 * 255.0 / (sum / n));
        }

        static double Luma(byte[] a, int i) { return 0.0722 * a[i] + 0.7152 * a[i + 1] + 0.2126 * a[i + 2]; }

        /// <summary>Fidelidad de la luminancia y sesgo medio por canal: un desajuste de matriz de color se veria aqui.</summary>
        static string ColorCheck(byte[] a, byte[] b)
        {
            double sum = 0; long n = a.Length / 4; var bias = new double[3];
            for (int i = 0; i < a.Length; i += 4)
            {
                double d = Luma(a, i) - Luma(b, i); sum += d * d;
                for (int c = 0; c < 3; c++) bias[c] += b[i + c] - a[i + c];
            }
            return string.Format("luminancia {0:0.0} dB, sesgo R {1:+0.00;-0.00} G {2:+0.00;-0.00} B {3:+0.00;-0.00}", 10 * Math.Log10(255 * 255.0 / Math.Max(1e-9, sum / n)), bias[2] / n, bias[1] / n, bias[0] / n);
        }

        /// <summary>Techo teorico: pasar a 4:2:0 y volver, sin compresion.</summary>
        static byte[] Subsample(byte[] a, int w, int h)
        {
            int cw = w / 2, ch = h / 2;
            var u = new double[cw * ch]; var v = new double[cw * ch];
            for (int y = 0; y < ch; y++)
                for (int x = 0; x < cw; x++)
                {
                    double r = 0, g = 0, b = 0;
                    for (int k = 0; k < 4; k++) { int i = ((y * 2 + (k >> 1)) * w + x * 2 + (k & 1)) * 4; b += a[i]; g += a[i + 1]; r += a[i + 2]; }
                    r /= 1020; g /= 1020; b /= 1020;
                    double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    u[y * cw + x] = (Math.Round((b - l) / 1.8556 * 224 + 128) - 128) / 224;
                    v[y * cw + x] = (Math.Round((r - l) / 1.5748 * 224 + 128) - 128) / 224;
                }
            var o = new byte[a.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    double l = (Math.Round(Luma(a, i) / 255 * 219 + 16) - 16) / 219;
                    double fx = Math.Max(0, Math.Min(cw - 1, (x + 0.5) / 2 - 0.5)), fy = Math.Max(0, Math.Min(ch - 1, (y + 0.5) / 2 - 0.5));
                    int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(cw - 1, x0 + 1), y1 = Math.Min(ch - 1, y0 + 1);
                    fx -= x0; fy -= y0;
                    double cu = (u[y0 * cw + x0] * (1 - fx) + u[y0 * cw + x1] * fx) * (1 - fy) + (u[y1 * cw + x0] * (1 - fx) + u[y1 * cw + x1] * fx) * fy;
                    double cv = (v[y0 * cw + x0] * (1 - fx) + v[y0 * cw + x1] * fx) * (1 - fy) + (v[y1 * cw + x0] * (1 - fx) + v[y1 * cw + x1] * fx) * fy;
                    double r = l + 1.5748 * cv, b = l + 1.8556 * cu, g = (l - 0.2126 * r - 0.0722 * b) / 0.7152;
                    o[i] = Byte(b); o[i + 1] = Byte(g); o[i + 2] = Byte(r); o[i + 3] = 255;
                }
            return o;
        }
        static byte Byte(double v) { return (byte)Math.Max(0, Math.Min(255, Math.Round(v * 255))); }

        static string Stats(List<double> v)
        {
            if (v.Count == 0) return "-";
            var s = v.OrderBy(x => x).ToList();
            return string.Format("media {0:0.0} · p95 {1:0.0} · máx {2:0.0} ms", s.Average(), s[(int)(s.Count * 0.95)], s[s.Count - 1]);
        }

        public static int Run(string[] args)
        {
            string source = args.Length > 0 ? args[0] : "patron";
            int w = args.Length > 1 ? int.Parse(args[1]) : 1920, h = args.Length > 2 ? int.Parse(args[2]) : 1080;
            bool hw = !args.Contains("sw");
            var codec = args.Contains("hevc") ? Codec.Hevc : Codec.H264;
            int mbps = 20;
            foreach (string a in args) if (a.StartsWith("mbps=")) mbps = int.Parse(a.Substring(5));

            var queue = new Queue<Encoded>();
            var submitted = new Dictionary<long, double>();
            var encodeMs = new List<double>(); var compareMs = new List<double>(); var submitMs = new List<double>();
            var sizes = new List<double>();
            EncodedHandler onFrame = delegate(long time, bool key, byte[] data, int length)
            {
                lock (queue)
                {
                    double now = Clock.Ms, t0;
                    if (submitted.TryGetValue(time, out t0)) encodeMs.Add(now - t0);
                    queue.Enqueue(new Encoded { Time = time, Key = key, Data = data, Length = length, At = now });
                    Monitor.Pulse(queue);
                }
            };

            Gpu gpu; ICapture cap;
            PatternCapture pattern = null;
            if (source == "real")
            {
                MonitorInfo mon = Monitors.List()[0];
                IDXGIAdapter1 ad; IDXGIOutput1 ou; DXGI_OUTPUT_DESC od;
                if (!Monitors.FindOutput(mon.Device, out ad, out ou, out od)) { Console.WriteLine("Sin salida DXGI"); return 1; }
                gpu = Gpu.Create(ad, false);
                var dx = new DxgiCapture(gpu, ou, od);
                Console.WriteLine("Monitor: " + mon.Label + " en memoria del sistema=" + dx.SystemMemory);
                cap = dx;
            }
            else if (source == "gdi") { gpu = Gpu.CreateBest(); cap = new GdiCapture(gpu, Monitors.List()[0].Bounds); }
            else
            {
                gpu = args.Contains("warp") ? Gpu.Create(null, true) : Gpu.CreateBest();
                cap = pattern = new PatternCapture(gpu, w, h, 60);
            }
            Console.WriteLine("GPU: " + gpu.Name + " · captura " + cap.Name + " " + cap.Width + "x" + cap.Height);

            var cursor = new CursorState();
            using (var pipe = new ScreenPipeline(gpu, cap.Width, cap.Height, onFrame))
            {
                pipe.Configure(codec, 1, 60, mbps * 1000000, hw);
                Console.WriteLine("Codificador: " + pipe.EncoderName + " hardware=" + pipe.HardwareEncoder + " " + pipe.StreamWidth + "x" + pipe.StreamHeight);
                using (var rx = new Receiver(pipe, hw))
                {
                    Console.WriteLine("Decodificador por hardware=" + rx.Hardware);
                    double start = Clock.Ms, limit = start + (source == "patron" ? 4000 : 2500), lastSubmit = 0;
                    int captured = 0, sent = 0, keys = 0;
                    bool wantKey = true;
                    Action drain = delegate
                    {
                        while (true)
                        {
                            Encoded e;
                            lock (queue) { if (queue.Count == 0) return; e = queue.Dequeue(); }
                            sizes.Add(e.Length); if (e.Key) keys++;
                            rx.Video(e, pipe.Tiles);
                        }
                    };
                    while (Clock.Ms < limit)
                    {
                        CaptureResult r = cap.Next(pipe.Target, pipe.TargetRtv, 20, cursor);
                        if (r == CaptureResult.Image)
                        {
                            captured++;
                            double t = Clock.Ms;
                            int changed = pipe.Compare(t);
                            compareMs.Add(Clock.Ms - t);
                            if (changed > 0)
                            {
                                pipe.Accept();
                                long time = (long)(Clock.Ms * 10000);
                                lock (queue) submitted[time] = Clock.Ms;
                                t = Clock.Ms;
                                if (pipe.Encode(time, wantKey, 200)) { sent++; wantKey = false; lastSubmit = Clock.Ms; }
                                submitMs.Add(Clock.Ms - t);
                            }
                        }
                        drain();
                    }
                    double seconds = (Clock.Ms - start) / 1000;
                    Thread.Sleep(60); drain();
                    Console.WriteLine("Movimiento: {0:0.0} capturas/s, {1:0.0} fotogramas/s, clave={2}, sin salir={3}", captured / seconds, sent / seconds, keys, pipe.Pending);
                    Console.WriteLine("  comparar   " + Stats(compareMs));
                    Console.WriteLine("  entregar   " + Stats(submitMs));
                    Console.WriteLine("  codificar  " + Stats(encodeMs));
                    Console.WriteLine("  decodif.   " + Stats(rx.DecodeMs));
                    if (sizes.Count > 0) Console.WriteLine("  tamaño     media {0:0.0} KB, máx {1:0} KB -> {2:0.0} Mb/s", sizes.Average() / 1024, sizes.Max() / 1024, sizes.Sum() * 8 / 1e6 / seconds);
                    byte[] original = pipe.ReadImage();
                    double motion = Psnr(original, rx.Renderer.ReadImage());

                    // Imagen quieta: repeticiones del video y despues baldosas exactas.
                    if (pattern != null) pattern.Moving = false;
                    for (int i = 0; i < 4; i++) { long time = (long)(Clock.Ms * 10000); lock (queue) submitted[time] = Clock.Ms; pipe.Encode(time, false, 200); Thread.Sleep(40); drain(); }
                    byte[] still = rx.Renderer.ReadImage();
                    double refined = Psnr(original, still);
                    Console.WriteLine("Color: " + ColorCheck(original, still));
                    if (pipe.StreamWidth == cap.Width) { byte[] top = Subsample(original, cap.Width, cap.Height); Console.WriteLine("  techo 4:2:0 {0:0.0} dB; {1}", Psnr(original, top), ColorCheck(original, top)); }
                    pipe.Tiles.Reset(Clock.Ms - 10000);
                    long bytes = 0; double packMs = 0, unpackMs = 0;
                    while (true)
                    {
                        var pk = new Packet(65536);
                        double t = Clock.Ms;
                        int px = pipe.WriteExact(pk, Clock.Ms, 0, 64);
                        var ms = new MemoryStream(pk.Data, 0, pk.Size);
                        packMs += Clock.Ms - t;
                        if (px == 0) break;
                        bytes += ms.Length;
                        t = Clock.Ms; rx.Exact(ms); unpackMs += Clock.Ms - t;
                    }
                    double exact = Psnr(original, rx.Renderer.ReadImage());
                    // Un fotograma de video posterior no debe estropear lo exacto.
                    { long time = (long)(Clock.Ms * 10000); pipe.Encode(time, false, 200); Thread.Sleep(60); drain(); }
                    double after = Psnr(original, rx.Renderer.ReadImage());
                    Console.WriteLine("Fidelidad: en movimiento {0:0.0} dB · quieta, solo vídeo {1:0.0} dB · con baldosas exactas {2}", motion, refined, double.IsInfinity(exact) ? "IDÉNTICA" : exact.ToString("0.0") + " dB");
                    Console.WriteLine("  exacta: {0} (de {1}), comprimir {2:0} ms, descomprimir {3:0} ms; tras otro fotograma: {4}", Util.Size(bytes), Util.Size((double)cap.Width * cap.Height * 3), packMs, unpackMs, double.IsInfinity(after) ? "sigue IDÉNTICA" : "PERDIDA " + after.ToString("0.0"));
                    bool ok = double.IsInfinity(exact) && double.IsInfinity(after) && rx.Frames > 0 && refined > 28;
                    Console.WriteLine(ok ? "RESULTADO: CORRECTO" : "RESULTADO: FALLO");
                    cap.Dispose();
                    return ok ? 0 : 1;
                }
            }
        }
    }
}
