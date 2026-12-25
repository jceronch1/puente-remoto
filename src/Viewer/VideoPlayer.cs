// Visor: decodifica, compone y presenta la imagen remota. Todo lo grafico ocurre en su propio hilo.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using Puente.Native;
using Puente.Net;
using Puente.Video;

namespace Puente.Viewer
{
    /// <summary>Medidas de la sesion para el panel de detalles.</summary>
    public sealed class VideoStats
    {
        public int Fps;
        public double LatencyMs;      // de la captura a la pantalla
        public string Encoder = "", Decoder = "";
        public int Width, Height, StreamWidth, StreamHeight;
        public double ExactShare;     // parte de la imagen que es identica al original
    }

    public sealed unsafe class VideoPlayer : IDisposable
    {
        struct Arrival { public Packet P; public double At; }

        readonly IntPtr hwnd;
        readonly object gate = new object();
        readonly Queue<Arrival> queue = new Queue<Arrival>();
        readonly Thread thread;
        int winWidth, winHeight;
        bool stopping, viewChanged, reset;

        // Vista
        bool fit = true;
        double panX, panY;
        bool pointerShown; int pointerX, pointerY;
        CursorImage pointerImage;

        // Solo en el hilo de video
        Gpu gpu;
        Renderer renderer;
        MfDecoder decoder;
        int epoch = -1, desktopWidth, desktopHeight, streamWidth, streamHeight;
        Codec codec;
        byte[] display;           // el ultimo aviso Display, para rehacerlo todo si falla la tarjeta de este equipo
        bool waitingKey, drawn, blank;
        int faults, silent; double faultAt; // fallos del decodificador e imagenes seguidas que se ha tragado
        byte[] mask = new byte[0];
        readonly byte[] row = new byte[1088 * 3 + 1];
        readonly byte[] tile = new byte[1088 * 64 * 4];
        string encoderName = "", decoderName = "";

        // Estadisticas
        readonly Queue<double> shown = new Queue<double>();
        readonly Queue<double> delays = new Queue<double>();
        int exactTiles;
        int restarts; double restartAt; // veces seguidas que el otro equipo empieza de cero sin que salga video, y la ultima

        /// <summary>Confirma un fotograma: serie y milisegundos desde que llego.</summary>
        public Action<uint, double> Ack;
        public Action NeedKey;
        /// <summary>Tamano del escritorio remoto, al empezar o al cambiar.</summary>
        public Action<int, int> SizeChanged;
        public Action<string> Failed;
        /// <summary>Diferencia entre el reloj del equipo remoto y el de este, en ms.</summary>
        public double ClockOffset;
        /// <summary>Se llama tras presentar cada imagen (pruebas).</summary>
        public Action Presented;
        /// <summary>Solo para pruebas: con el siguiente fotograma falla el decodificador (1) o la tarjeta grafica (2).</summary>
        public volatile int TestFault;

        public VideoPlayer(IntPtr hwnd, int width, int height)
        {
            this.hwnd = hwnd; winWidth = width; winHeight = height;
            thread = Util.Start("Vídeo", ThreadPriority.AboveNormal, Run);
        }

        public int DesktopWidth { get { return desktopWidth; } }
        public int DesktopHeight { get { return desktopHeight; } }

        /// <summary>
        /// El otro equipo empieza de cero una y otra vez y no llega ningun video. Asi se quedan las versiones anteriores a la 1.3
        /// cuando les falla el codificador: de su pantalla solo se ven trozos sueltos.
        /// </summary>
        public bool HostFails { get { lock (shown) return restarts >= 6 && Clock.Ms - restartAt < 5000; } }
        void Restarted(bool again) { lock (shown) { restarts = again ? restarts + 1 : 0; restartAt = Clock.Ms; } }

        // ------------------------------------------------------------ desde otros hilos

        /// <summary>Entrega un mensaje de video; el reproductor lo libera al terminar.</summary>
        public void Post(Packet p)
        {
            p.Kept = true;
            var a = new Arrival(); a.P = p; a.At = Clock.Ms;
            lock (gate)
            {
                if (stopping) { p.Dispose(); return; }
                queue.Enqueue(a);
                Monitor.Pulse(gate);
            }
        }

        public void Resize(int width, int height) { lock (gate) { winWidth = width; winHeight = height; viewChanged = true; Monitor.Pulse(gate); } }
        public void SetView(bool fitToWindow, double x, double y) { lock (gate) { fit = fitToWindow; panX = x; panY = y; viewChanged = true; Monitor.Pulse(gate); } }
        public void Redraw() { lock (gate) { viewChanged = true; Monitor.Pulse(gate); } }

        /// <summary>Dibuja el puntero remoto sobre la imagen (cuando no coincide con el local).</summary>
        public void SetPointer(bool visible, int x, int y, CursorImage image)
        {
            lock (gate)
            {
                if (pointerShown == visible && (!visible || (pointerX == x && pointerY == y && pointerImage == image))) return;
                pointerShown = visible; pointerX = x; pointerY = y; pointerImage = image;
                viewChanged = true; Monitor.Pulse(gate);
            }
        }

        /// <summary>Al reconectar: descarta lo pendiente, pero deja en pantalla la ultima imagen.</summary>
        public void Reset()
        {
            lock (gate) { while (queue.Count > 0) queue.Dequeue().P.Dispose(); reset = true; Monitor.Pulse(gate); }
        }

        /// <summary>Donde cae la imagen dentro de la ventana.</summary>
        public ViewRect CurrentView()
        {
            lock (gate) return View(winWidth, winHeight, fit, panX, panY);
        }
        ViewRect View(int w, int h, bool f, double x, double y)
        {
            return f ? ViewRect.Fit(desktopWidth, desktopHeight, w, h) : ViewRect.Actual(desktopWidth, desktopHeight, w, h, x, y);
        }

        public VideoStats Stats()
        {
            var s = new VideoStats();
            lock (shown)
            {
                double now = Clock.Ms;
                while (shown.Count > 0 && now - shown.Peek() > 1000) { shown.Dequeue(); if (delays.Count > shown.Count) delays.Dequeue(); }
                s.Fps = shown.Count;
                if (delays.Count > 0) { double sum = 0; foreach (double d in delays) sum += d; s.LatencyMs = sum / delays.Count; }
                s.Encoder = encoderName; s.Decoder = decoderName;
                s.Width = desktopWidth; s.Height = desktopHeight; s.StreamWidth = streamWidth; s.StreamHeight = streamHeight;
                s.ExactShare = mask.Length == 0 ? 0 : (double)exactTiles / mask.Length;
            }
            return s;
        }

        // ------------------------------------------------------------ hilo de video

        void Run()
        {
            Win32.timeBeginPeriod(1);
            int failures = 0;
            try
            {
                while (true)
                {
                    Arrival item = new Arrival(); bool has, last, view; int w, h; ViewRect v; bool ptr; int px, py; CursorImage pi; bool clear;
                    lock (gate)
                    {
                        while (queue.Count == 0 && !viewChanged && !stopping && !reset) Monitor.Wait(gate);
                        if (stopping) return;
                        clear = reset; reset = false;
                        has = queue.Count > 0;
                        if (has) item = queue.Dequeue();
                        last = queue.Count == 0;
                        view = viewChanged; if (last) viewChanged = false;
                        w = winWidth; h = winHeight; ptr = pointerShown; px = pointerX; py = pointerY; pi = pointerImage;
                    }
                    try
                    {
                        if (clear) { epoch = -1; DisposeDecoder(); display = null; Restarted(false); }
                        if (gpu == null)
                        {
                            gpu = Gpu.CreateBest(); renderer = new Renderer(gpu, hwnd, w, h);
                            if (display != null) Display(new Reader(display, 1, display.Length));
                            else if (desktopWidth > 0) renderer.SetDesktop(desktopWidth, desktopHeight);
                        }
                        double captured = 0;
                        if (has) captured = Handle(item);
                        if (TestFault == 2) { TestFault = 0; throw new InvalidOperationException("Prueba de fallo de la tarjeta"); }
                        // Si hay mas fotogramas esperando, solo se presenta el ultimo.
                        if (last && (drawn || view))
                        {
                            drawn = false;
                            renderer.ResizeWindow(w, h);
                            lock (gate) v = View(w, h, fit, panX, panY);
                            renderer.Present(v, ptr ? pi : null, px, py);
                            if (Presented != null) Presented();
                        }
                        if (captured > 0) lock (shown) { shown.Enqueue(Clock.Ms); delays.Enqueue(Math.Max(0, Clock.Ms - (captured - ClockOffset))); }
                        failures = 0;
                    }
                    catch (Exception e)
                    {
                        Log.Error("Vídeo", e);
                        DisposeDecoder(); DisposeGpu();
                        epoch = -1; blank = true;
                        if (++failures > 5) { if (Failed != null) Failed("No se puede mostrar el vídeo en este equipo: " + e.Message); return; }
                        Thread.Sleep(100 * failures);
                        Restarted(false); // si vuelve a empezar es porque se le pide
                        if (NeedKey != null) NeedKey();
                    }
                    finally { if (has) item.P.Dispose(); }
                }
            }
            finally
            {
                DisposeDecoder(); DisposeGpu();
                lock (gate) { stopping = true; while (queue.Count > 0) queue.Dequeue().P.Dispose(); }
                Win32.timeEndPeriod(1);
            }
        }

        // Devuelve el momento de captura (reloj remoto) si el mensaje era un fotograma nuevo.
        double Handle(Arrival a)
        {
            Reader r = a.P.Read();
            switch (a.P.Type)
            {
                case Msg.Display:
                    display = new byte[a.P.Size]; Buffer.BlockCopy(a.P.Data, 0, display, 0, display.Length);
                    blank = false; // lo que sigue trae la imagen entera
                    Restarted(true);
                    if (restarts == 6) Log.Warn("El otro equipo empieza de cero una y otra vez, sin llegar a enviar vídeo");
                    Display(r);
                    return 0;
                case Msg.Video: return Video(r, a.At);
                case Msg.Exact: return Exact(r, a.At);
            }
            return 0;
        }

        void Display(Reader r)
        {
            int e = r.U8(); r.U8();
            int w = r.U16(), h = r.U16();
            var format = (Codec)r.U8();
            int sw = r.U16(), sh = r.U16();
            string name = r.Str(256);
            if (name != encoderName) Log.Info("El otro equipo codifica con: " + name);
            encoderName = name;
            if (w < 16 || h < 16 || w > 16384 || h > 16384 || sw < 16 || sh < 16 || sw > 8192 || sh > 8192) throw new InvalidDataException("Tamaño de pantalla no válido");
            bool changed = w != desktopWidth || h != desktopHeight;
            desktopWidth = w; desktopHeight = h; streamWidth = sw; streamHeight = sh; codec = format;
            lock (shown) { mask = new byte[(w + 63) / 64 * ((h + 63) / 64)]; exactTiles = 0; }
            renderer.SetDesktop(w, h);
            NewDecoder();
            epoch = e;
            if (changed && SizeChanged != null) SizeChanged(w, h);
        }

        // El de la tarjeta grafica, salvo que haya fallado dos veces seguidas: entonces, el de Windows por software.
        void NewDecoder()
        {
            DisposeDecoder();
            decoder = MfDecoder.Create(gpu, codec, streamWidth, streamHeight, faults < 2, Draw);
            decoderName = decoder.Hardware ? gpu.Name : "Software";
            waitingKey = true; silent = 0;
        }

        void Draw(ref DecodedFrame f) { renderer.DrawVideo(ref f, streamWidth, streamHeight); drawn = true; }

        double Video(Reader r, double at)
        {
            int e = r.U8();
            uint seq = r.U32();
            int flags = r.U8();
            double captured = r.F64();
            double result = 0;
            if (e == epoch && decoder != null)
            {
                bool key = (flags & 1) != 0;
                if (key) waitingKey = false;
                if (!waitingKey)
                {
                    TileMap.ReadMask(r, mask, mask.Length);
                    // Las baldosas exactas se perdieron con la tarjeta: mejor las del video que dejarlas en negro.
                    if (blank) { for (int i = 0; i < mask.Length; i++) mask[i] = 1; blank = false; }
                    int exact = 0;
                    for (int i = 0; i < mask.Length; i++) if (mask[i] == 0) exact++;
                    exactTiles = exact;
                    renderer.SetMask(mask);
                    try
                    {
                        if (TestFault == 1) { TestFault = 0; throw new NativeException("Prueba de fallo del decodificador", -1); }
                        silent = decoder.Decode(r.Data, r.Pos, r.Remaining, (long)(captured * 10000)) > 0 ? 0 : silent + 1;
                        if (silent > 20) throw new NativeException("No entrega imágenes", 0);
                        if (silent == 0 && restarts > 0) Restarted(false);
                    }
                    catch (NativeException ex)
                    {
                        // Flujo danado o decodificador en mal estado: se empieza de nuevo con un fotograma clave.
                        gpu.CheckAlive();
                        Log.Warn("Decodificador reiniciado: " + ex.Message);
                        if (faults < 2) faults = at - faultAt > 60000 ? 1 : faults + 1;
                        faultAt = at;
                        NewDecoder(); Restarted(false);
                        if (NeedKey != null) NeedKey();
                    }
                    if ((flags & 2) == 0) result = captured;
                }
            }
            if (Ack != null) Ack(seq, Clock.Ms - at);
            return result;
        }

        double Exact(Reader r, double at)
        {
            int e = r.U8();
            uint seq = r.U32();
            double captured = r.F64();
            if (e == epoch)
            {
                int n = r.U16(), tiles = 0;
                var rects = new TileRect[n];
                for (int i = 0; i < n; i++)
                {
                    rects[i].X = r.U16(); rects[i].Y = r.U16(); rects[i].Width = r.U16(); rects[i].Height = r.U16();
                    if (rects[i].Width < 1 || rects[i].Width > 1088 || rects[i].Height < 1 || rects[i].Height > 64) throw new InvalidDataException("Baldosa no válida");
                    tiles += (rects[i].Width + 63) / 64;
                }
                using (var z = new BufferedStream(new DeflateStream(r.Rest(), CompressionMode.Decompress), 64 * 1024))
                    fixed (byte* p = tile)
                        foreach (TileRect q in rects)
                        {
                            ExactCodec.Unfilter(z, p, q.Width * 4, q.Width, q.Height, row);
                            renderer.DrawExact(q.X, q.Y, q.Width, q.Height, (IntPtr)p, q.Width * 4);
                        }
                exactTiles = Math.Min(mask.Length, exactTiles + tiles);
                drawn = true;
            }
            else captured = 0;
            if (Ack != null) Ack(seq, Clock.Ms - at);
            return captured;
        }

        /// <summary>Copia de la imagen remota actual (pruebas y capturas). Debe pedirse con el video en calma.</summary>
        public byte[] Snapshot() { Renderer q = renderer; return q == null ? null : q.ReadImage(); }

        void DisposeDecoder() { if (decoder != null) { decoder.Dispose(); decoder = null; } }
        void DisposeGpu() { if (renderer != null) { renderer.Dispose(); renderer = null; } if (gpu != null) { gpu.Dispose(); gpu = null; } }

        public void Dispose()
        {
            lock (gate) { stopping = true; Monitor.PulseAll(gate); }
            if (Thread.CurrentThread != thread) thread.Join(3000);
        }
    }

    /// <summary>Forma del puntero remoto convertida a BGRA.</summary>
    public sealed class CursorImage
    {
        public int Width, Height, HotX, HotY;
        public byte[] Bgra;

        /// <summary>
        /// Convierte los tres formatos de Windows. Los puntos que "invierten" el fondo (cursor de texto clasico) no se
        /// pueden expresar en BGRA: se dibujan en negro con un borde blanco, visible sobre cualquier fondo.
        /// </summary>
        public static CursorImage From(Reader r)
        {
            int type = r.U8();
            var c = new CursorImage();
            int w = r.U16(), h = r.U16(), pitch = r.U16();
            c.HotX = r.U16(); c.HotY = r.U16();
            if (w < 1 || h < 1 || w > 1024 || h > 2048 || pitch < w / 8 || pitch > 8192) throw new InvalidDataException("Puntero no válido");
            var src = new byte[pitch * h];
            using (var z = new DeflateStream(r.Rest(), CompressionMode.Decompress))
                for (int at = 0, n; at < src.Length && (n = z.Read(src, at, src.Length - at)) > 0; ) at += n;

            bool mono = type == 1;
            if (mono) h /= 2;
            var d = new byte[w * h * 4];
            var invert = new bool[w * h];
            bool any = false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    if (mono)
                    {
                        int bit = 0x80 >> (x & 7);
                        bool and = (src[y * pitch + (x >> 3)] & bit) != 0, xor = (src[(y + h) * pitch + (x >> 3)] & bit) != 0;
                        if (and && xor) { invert[y * w + x] = any = true; }
                        else if (!and) { byte v = (byte)(xor ? 255 : 0); d[o] = d[o + 1] = d[o + 2] = v; d[o + 3] = 255; }
                        continue;
                    }
                    int s = y * pitch + x * 4;
                    if (type == 2) { d[o] = src[s]; d[o + 1] = src[s + 1]; d[o + 2] = src[s + 2]; d[o + 3] = src[s + 3]; continue; }
                    // Tipo 4: el alfa indica si el punto sustituye al fondo o se combina con el (XOR).
                    if (src[s + 3] == 0) { d[o] = src[s]; d[o + 1] = src[s + 1]; d[o + 2] = src[s + 2]; d[o + 3] = 255; }
                    else if ((src[s] | src[s + 1] | src[s + 2]) != 0) invert[y * w + x] = any = true;
                }
            if (any)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int o = (y * w + x) * 4;
                        if (invert[y * w + x]) { d[o] = d[o + 1] = d[o + 2] = 0; d[o + 3] = 255; continue; }
                        if (d[o + 3] != 0) continue;
                        for (int k = 0; k < 9; k++)
                        {
                            int nx = x + k % 3 - 1, ny = y + k / 3 - 1;
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h || !invert[ny * w + nx]) continue;
                            d[o] = d[o + 1] = d[o + 2] = 255; d[o + 3] = 255; break;
                        }
                    }
            c.Width = w; c.Height = h; c.Bgra = d;
            return c;
        }
    }
}
