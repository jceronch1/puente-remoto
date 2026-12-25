// Emisor de pantalla: captura, decide que enviar y con que calidad, y mantiene la cola vacia.
using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Native;
using Puente.Net;
using Puente.Video;

namespace Puente.Host
{
    public sealed class ScreenSender : IDisposable
    {
        /// <summary>Solo para pruebas: imagen sintetica en lugar de la pantalla real.</summary>
        public static Func<Gpu, ICapture> TestSource;
        /// <summary>Solo para pruebas: obliga a codificar por software.</summary>
        public static bool TestSoftware;
        /// <summary>Solo para pruebas: cuenta cada envio.</summary>
        public static Action<string> Trace;

        sealed class FrameInfo { public int Qp; public double Pixels, Weight, Extra; public bool Repeat; }

        readonly Channel channel;
        readonly bool viewerHasHevc, service;
        readonly LinkMeter link = new LinkMeter();
        readonly QualityControl quality = new QualityControl();
        readonly Dictionary<long, FrameInfo> frames = new Dictionary<long, FrameInfo>();
        readonly HashSet<string> gdiOnly = new HashSet<string>();
        readonly object emit = new object();
        readonly CursorState cursor = new CursorState();
        Thread thread;

        volatile ViewOptions options;
        volatile bool stopping, keyWanted = true, viewerLost;
        volatile int optionsSerial;

        Gpu gpu;
        ICapture capture;
        ScreenPipeline pipe;
        Gpu pipeGpu;
        byte epoch;
        uint seq;
        long lastTime;
        double scale = 1, slowSince, fastSince;
        int bitrate, sentShape = -1, sentX, sentY;
        bool sentVisible, cursorSent;
        HostStatus status = HostStatus.Normal;
        string sentMonitors = "";
        double bytesPerTile = 1500, nextExactAt, nextBitrateAt, nextReachAt;
        int errors, stuckProgress;
        double stuck, stuckAt;
        bool renew; // falta preparar un codificador

        /// <summary>Rectangulo de la pantalla que se esta viendo, en coordenadas del escritorio.</summary>
        public event Action<RECT> ScreenChanged;

        public LinkMeter Link { get { return link; } }

        public ScreenSender(Channel channel, ViewOptions options, bool viewerHasHevc, bool service)
        {
            this.channel = channel; this.options = options; this.viewerHasHevc = viewerHasHevc; this.service = service;
            quality.Mode = options.Quality;
        }

        public void Start() { thread = Util.Start("Pantalla", ThreadPriority.AboveNormal, Run); }

        public void Update(ViewOptions o) { options = o; optionsSerial++; link.Wake(); }
        /// <summary>El visor se ha quedado sin imagen, o sin poder seguir el video.</summary>
        public void NeedKey() { viewerLost = true; link.Wake(); }
        public void Acked(uint s, double held) { link.Acked(s, held); }

        // ------------------------------------------------------------ ciclo de vida

        void Run()
        {
            Win32.timeBeginPeriod(1);
            // Mientras haya alguien conectado, ni suspender el equipo ni apagar la pantalla.
            Win32.SetThreadExecutionState(unchecked((int)0x80000000) | 1 | 2);
            try
            {
                while (!stopping)
                {
                    try
                    {
                        if (!Open()) { link.Wait(200); continue; }
                        Pump();
                    }
                    catch (Exception e)
                    {
                        if (stopping || channel.Closed) break;
                        bool encoder = e is EncoderException, alive = gpu != null && gpu.Alive;
                        Log.Error(encoder ? "Codificador" : "Pantalla", e);
                        // Si la tarjeta se ha caido con el codificador trabajando, puede haber sido el.
                        if (pipe != null && (encoder || !alive)) pipe.BlameEncoder(e, encoder && alive);
                        if (encoder && alive) { renew = true; continue; } // lo demas funciona: se sigue al momento con otro codificador
                        if (++errors >= 3) SetStatus(HostStatus.Trouble, e.Message);
                        DisposePipe(); DisposeGpu(); // la tarjeta puede haberse reiniciado: se empieza de cero
                        link.Wait(Math.Min(100 * errors, 2000));
                    }
                }
            }
            finally
            {
                DisposePipe(); DisposeGpu();
                Win32.SetThreadExecutionState(unchecked((int)0x80000000));
                Win32.timeEndPeriod(1);
            }
        }

        bool Open()
        {
            if (capture != null) { capture.Dispose(); capture = null; }
            Desktop.Follow();
            if (TestSource != null)
            {
                if (gpu == null) gpu = Gpu.CreateBest();
                capture = TestSource(gpu);
                var only = new ScreenInfo(); only.Width = capture.Width; only.Height = capture.Height; only.Primary = true;
                SendMonitors(new[] { only }, 0);
            }
            else
            {
                if (Desktop.InputIsOutOfReach()) { SetStatus(HostStatus.SecureDesktop); return false; }
                List<MonitorInfo> list = Monitors.List();
                if (list.Count == 0) { SetStatus(HostStatus.NoScreen); return false; }
                int index = Math.Min(options.Monitor, list.Count - 1);
                capture = OpenCapture(list[index]);
                if (capture == null) { SetStatus(HostStatus.SecureDesktop); return false; }
                var infos = new List<ScreenInfo>();
                foreach (MonitorInfo m in list) { var s = new ScreenInfo(); s.Width = m.Bounds.Width; s.Height = m.Bounds.Height; s.Primary = m.Primary; infos.Add(s); }
                SendMonitors(infos, index);
                Action<RECT> h = ScreenChanged;
                if (h != null) h(list[index].Bounds);
            }
            if (status != HostStatus.Trouble) SetStatus(HostStatus.Normal);

            if (pipe != null && (pipeGpu != gpu || pipe.Width != capture.Width || pipe.Height != capture.Height)) DisposePipe();
            if (pipe == null)
            {
                pipe = new ScreenPipeline(gpu, capture.Width, capture.Height, OnEncoded);
                pipeGpu = gpu;
                renew = true;
            }
            if (renew) Configure();
            return true;
        }

        ICapture OpenCapture(MonitorInfo m)
        {
            IDXGIAdapter1 adapter; IDXGIOutput1 output; DXGI_OUTPUT_DESC desc;
            if (!gdiOnly.Contains(m.Device) && Monitors.FindOutput(m.Device, out adapter, out output, out desc))
            {
                try
                {
                    DXGI_ADAPTER_DESC1 ad;
                    HR.Check(adapter.GetDesc1(out ad), "GetDesc1");
                    if (gpu == null || gpu.Luid != ad.AdapterLuid) { DisposePipe(); DisposeGpu(); gpu = Gpu.Create(adapter, false); }
                    var c = new DxgiCapture(gpu, output, desc);
                    if (!c.SystemMemory) { Log.Info("Captura DXGI de " + m.Label + " con " + gpu.Name); return c; }
                    // Sin GPU, DXGI puede entregar imagenes a medio dibujar; GDI no.
                    c.Dispose();
                    gdiOnly.Add(m.Device);
                }
                catch (NativeException e)
                {
                    if (e.Code == HR.E_ACCESSDENIED) return null; // escritorio protegido
                    Log.Warn("DXGI no disponible: " + e.Message);
                    if (e.Code == HR.DXGI_ERROR_UNSUPPORTED) gdiOnly.Add(m.Device);
                }
                finally { Marshal.ReleaseComObject(output); Marshal.ReleaseComObject(adapter); }
            }
            if (gpu == null) gpu = Gpu.CreateBest();
            Log.Info("Captura GDI de " + m.Label);
            return new GdiCapture(gpu, m.Bounds);
        }

        void Configure()
        {
            double rate = link.Rate;
            bitrate = TargetBitrate(rate);
            lock (emit)
            {
                epoch++;
                lock (frames) frames.Clear();
            }
            pipe.Configure(Codec.H264, scale, Math.Max(options.Fps, 30), bitrate, !TestSoftware);
            quality.Total = (double)pipe.StreamWidth * pipe.StreamHeight;
            stuckProgress = -1; renew = false;
            Announce();
        }

        // Describe la imagen y la envia entera: el visor empieza de cero, o ha perdido la que tenia.
        void Announce()
        {
            pipe.Tiles.Reset(Clock.Ms);
            var p = Packet.Create(Msg.Display);
            p.U8(epoch).U8(options.Monitor).U16(pipe.Width).U16(pipe.Height).U8((int)pipe.Codec).U16(pipe.StreamWidth).U16(pipe.StreamHeight).Str(pipe.EncoderName, 256);
            channel.Send(Lane.Video, p);
            keyWanted = true;
        }

        static int TargetBitrate(double rate) { return (int)Util.Clamp(rate * 8000 * 0.9, 600000, 80000000); }

        void DisposePipe() { if (pipe != null) { pipe.Dispose(); pipe = null; pipeGpu = null; } }

        void DisposeGpu()
        {
            if (capture != null) { capture.Dispose(); capture = null; }
            if (gpu != null) { gpu.Dispose(); gpu = null; }
        }

        // ------------------------------------------------------------ bucle principal

        void Pump()
        {
            int serial = optionsSerial, monitor = options.Monitor;
            double nextAt = 0, lastSubmit = 0, lastChange = 0, capturedAt = Clock.Ms, begun = capturedAt;

            while (!stopping)
            {
                if (serial != optionsSerial)
                {
                    serial = optionsSerial;
                    quality.Mode = options.Quality;
                    if (options.Monitor != monitor && TestSource == null) return;
                }
                double now = Clock.Ms;
                if (errors > 0 && now - begun > 3000) { errors = 0; if (status == HostStatus.Trouble) SetStatus(HostStatus.Normal); }
                Rescale(now);
                if (viewerLost) { viewerLost = false; Announce(); }
                double interval = Interval();

                pipe.CheckEncoder();
                bool full = pipe.Pending >= 3;
                if (full) Stuck(now);
                // Nada de colas: si el visor aun no ha confirmado lo anterior, se espera y luego se envia lo mas nuevo.
                if (full || !link.HasRoom(interval)) { link.Wait(4); if (channel.Closed) return; continue; }
                double wait = nextAt - now;
                if (wait >= 1) { Thread.Sleep((int)wait); continue; }

                // DXGI bloquea la tarjeta mientras espera una imagen: con el codificador trabajando se pregunta sin esperar.
                bool coding = pipe.Pending > 0;
                CaptureResult r = capture.Next(pipe.Target, pipe.TargetRtv, coding || pipe.Tiles.Waiting > 0 || keyWanted ? 0 : IdleTimeout(now), cursor);
                if (r == CaptureResult.Lost) return;
                now = Clock.Ms;
                if (r == CaptureResult.Image)
                {
                    bool first = pipe.Tiles.Waiting == 0;
                    if (pipe.Compare(now) > 0)
                    {
                        pipe.Accept();
                        if (first) capturedAt = now;
                        lastChange = now;
                    }
                }
                SendCursor();
                AdjustBitrate(now);
                CheckReach(now);

                if (!pipe.CanEncode)
                {
                    if (SendPlain(capturedAt)) nextAt = Math.Max(nextAt + interval, now + interval * 0.6);
                    else if (keyWanted) link.Wait(2);
                    continue;
                }
                if (pipe.Tiles.Waiting > 0 && !keyWanted && SendCold(capturedAt) && pipe.Tiles.Waiting == 0)
                {
                    nextAt = Math.Max(nextAt + interval, now + interval * 0.6);
                    continue;
                }
                if (pipe.Tiles.Waiting > 0 || keyWanted)
                {
                    bool key = keyWanted, repeat = pipe.Tiles.Waiting == 0;
                    double pixels = quality.Total * (key ? 1 : (double)pipe.Tiles.Waiting / pipe.Tiles.Count);
                    int qp = quality.Choose(pixels, key, now, link.Rate, interval);
                    if (Submit(repeat ? now : capturedAt, key, qp, pixels, repeat))
                    {
                        if (key) keyWanted = false;
                        pipe.Tiles.Sent();
                        lastSubmit = now;
                        nextAt = Math.Max(nextAt + interval, now + interval * 0.6);
                        // Lo que no se mueve queda perfecto aunque en otra parte haya un video en marcha.
                        if (!key && !repeat) SendExact(now, true, (int)(interval * 2));
                    }
                    else { if (pipe.HasImage) Stuck(now); link.Wait(2); }
                    continue;
                }

                // Pantalla en calma: vaciar el codificador, afinar lo que salio ligero y mandar las baldosas exactas.
                if (pipe.Pending > 0 && now - lastSubmit > 60) { if (!Submit(now, false, quality.RoughQp, 0, true)) Stuck(now); lastSubmit = now; }
                else if (!RefineByVideo()) SendExact(now, now - lastChange < 150, 384);
                else if (now - lastSubmit > Math.Max(interval, 30) && Submit(now, false, quality.RefineQp(link.Rate * 80), 0, true)) lastSubmit = now;
                if (coding && r == CaptureResult.Timeout) Thread.Sleep(1);
            }
        }

        // Lo que salio con poca calidad se afina por el camino mas corto. En una conexion lenta con texto en pantalla,
        // las baldosas exactas ocupan menos que otro fotograma bueno, y ademas dejan sitio a lo que vaya cambiando.
        bool RefineByVideo()
        {
            double video = quality.RefineCost;
            int inexact = pipe.Tiles.Inexact;
            if (video <= 0 || inexact == 0) return false;
            double rate = link.Rate;
            if (video > rate * 60 && inexact * bytesPerTile < video * 1.3) return false;
            return quality.RefineQp(rate * 80) <= quality.RoughQp - 3;
        }

        // El codificador ni admite ni entrega nada. El tiempo se suma a trozos, para no achacarle una pausa de todo el equipo.
        void Stuck(double now)
        {
            int progress = pipe.EncoderProgress;
            stuck = progress != stuckProgress ? 0 : stuck + Math.Min(now - stuckAt, 50);
            stuckProgress = progress; stuckAt = now;
            if (stuck > 2500) pipe.GiveUpEncoder();
        }

        double Interval() { return 1000.0 / Math.Min(options.Fps, pipe.HardwareEncoder ? 144 : 30); }

        double StillAge { get { return link.Rate > 5000 ? 120 : 250; } }

        int IdleTimeout(double now)
        {
            if (RefineByVideo()) return 12;
            double next = pipe.Tiles.NextStillIn(now, StillAge);
            if (next < 0) return 100;
            return (int)Util.Clamp(Math.Max(next, nextExactAt - now), 1, 100);
        }

        bool Submit(double at, bool key, int qp, double pixels, bool repeat)
        {
            long time = Math.Max(lastTime + 1, (long)(at * 10000));
            var info = new FrameInfo(); info.Qp = qp; info.Pixels = pixels; info.Repeat = repeat;
            // El codificador puede terminar antes de que Encode vuelva: se anota antes y se deshace si no lo admite.
            info.Weight = quality.Sent(pixels, key, qp, Clock.Ms, out info.Extra);
            lock (frames) frames[time] = info;
            pipe.SetMinQp(qp);
            if (!pipe.Encode(time, key, 20)) { lock (frames) frames.Remove(time); quality.Undo(); return false; }
            lastTime = time;
            return true;
        }

        // Llamado por el codificador, desde su propio hilo si es por hardware.
        void OnEncoded(long time, bool key, byte[] data, int length)
        {
            FrameInfo info;
            lock (frames) { if (frames.TryGetValue(time, out info)) frames.Remove(time); }
            var p = Packet.Create(Msg.Video, length + 256);
            lock (emit)
            {
                uint s = ++seq;
                p.U8(epoch).U32(s).U8((key ? 1 : 0) | (info != null && info.Repeat ? 2 : 0)).F64(time / 10000.0);
                // La mascara se calcula al enviar: dice que baldosas del visor no son ya exactas.
                pipe.Tiles.WriteMask(p);
                p.Raw(data, 0, length);
                link.Queued(s, p.Size, true);
                channel.Send(Lane.Video, p, delegate { link.Started(s); });
            }
            Pool.Return(data);
            if (Trace != null) Trace((key ? "clave " : "video ") + length + " B, qp " + (info == null ? -1 : info.Qp) + (info != null && info.Repeat ? " (repetido)" : "") + ", caudal " + link.Rate.ToString("0") + " B/ms, base " + link.Rtt.ToString("0.0") + " ms");
            if (info != null) quality.Encoded(length, info.Qp, info.Pixels, info.Weight, info.Extra);
        }

        // Cambios pequenos y sueltos, sin pasar por el codificador: llegan antes y ya perfectos.
        bool SendCold(double captured)
        {
            double rate = link.Rate;
            int limit = (int)Util.Clamp(Math.Min(rate * 30, quality.Available(Clock.Ms, rate)) / bytesPerTile, 1, 96);
            List<TileRect> list = pipe.Tiles.TakeCold(limit);
            if (list.Count == 0) return false;
            Packet p = NewExact(captured);
            int pixels = pipe.WriteExact(p, list);
            quality.Spend(p.Size);
            EmitExact(p, pixels, true);
            return true;
        }

        // Sin ningun codificador que funcione, todo va sin perdida: lo mas nuevo de cada baldosa, al ritmo que admite la conexion.
        bool SendPlain(double captured)
        {
            if (!pipe.HasImage) return false;
            if (keyWanted) { keyWanted = false; pipe.Tiles.Reset(Clock.Ms); }
            List<TileRect> list = pipe.Tiles.TakeWaiting((int)Util.Clamp(link.Rate * 30 / bytesPerTile, 2, 96));
            if (list.Count == 0) return false;
            Packet p = NewExact(captured);
            EmitExact(p, pipe.WriteExact(p, list), true);
            return true;
        }

        void SendExact(double now, bool busy, int most)
        {
            if (pipe.Tiles.Inexact == 0 || now < nextExactAt) return;
            double rate = link.Rate;
            int tiles = (int)Util.Clamp(rate * (busy ? 6 : 25) / bytesPerTile, busy ? 1 : 2, most);
            Packet p = NewExact(0);
            int pixels = pipe.WriteExact(p, now, StillAge, tiles);
            if (pixels == 0) { p.Dispose(); return; }
            // Con movimiento en otra zona, lo exacto se queda como mucho con una cuarta parte de la conexion.
            nextExactAt = busy ? now + p.Size / rate * 4 : 0;
            if (busy) quality.Spend(p.Size);
            EmitExact(p, pixels, false);
        }

        // captured: momento de la captura, o 0 si solo mejora lo que ya se ve.
        Packet NewExact(double captured) { return Packet.Create(Msg.Exact, 64 * 1024).U8(epoch).U32(0).F64(captured); }

        void EmitExact(Packet p, int pixels, bool change)
        {
            int size = p.Size;
            if (Trace != null) Trace("exacto " + pixels / 4096 + " baldosas, " + size + " B");
            bytesPerTile += (size * 4096.0 / pixels - bytesPerTile) * 0.4;
            lock (emit)
            {
                uint s = ++seq;
                p.Size = 2; p.U32(s); p.Size = size;
                link.Queued(s, size, change);
                channel.Send(Lane.Video, p, delegate { link.Started(s); });
            }
        }

        // Windows no deja que un programa normal maneje las ventanas abiertas como administrador: mejor explicarlo.
        void CheckReach(double now)
        {
            if (service || TestSource != null || now < nextReachAt || status == HostStatus.Trouble) return;
            nextReachAt = now + 1000;
            SetStatus(Integrity.ForegroundIsHigher() ? HostStatus.ControlDenied : HostStatus.Normal);
        }

        void AdjustBitrate(double now)
        {
            if (now < nextBitrateAt) return;
            nextBitrateAt = now + 500;
            int target = TargetBitrate(link.Rate);
            if (Math.Abs(target - bitrate) < bitrate * 0.2) return;
            bitrate = target;
            pipe.SetBitrate(target);
        }

        // En conexiones muy lentas se codifica a la mitad de tamano: el movimiento sigue siendo fluido y la nitidez
        // vuelve con las baldosas exactas en cuanto la imagen se detiene.
        void Rescale(double now)
        {
            if (!link.Known || !pipe.CanEncode) return;
            double rate = link.Rate;
            if (rate < 170) { if (slowSince == 0) slowSince = now; } else slowSince = 0;
            if (rate > 420) { if (fastSince == 0) fastSince = now; } else fastSince = 0;
            double wanted = scale;
            if (scale == 1 && slowSince > 0 && now - slowSince > 2500) wanted = 0.5;
            else if (scale < 1 && fastSince > 0 && now - fastSince > 6000) wanted = 1;
            if (wanted == scale) return;
            scale = wanted; slowSince = fastSince = 0;
            Log.Info("Conexión de " + (rate * 8 / 1000).ToString("0.0") + " Mb/s: vídeo a escala " + scale);
            Configure();
        }

        // ------------------------------------------------------------ puntero, pantallas y estado

        void SendCursor()
        {
            if (cursor.ShapeSerial != sentShape && cursor.Pixels.Length > 0)
            {
                sentShape = cursor.ShapeSerial;
                var p = Packet.Create(Msg.CursorShape, 4096);
                p.U8(cursor.Type).U16(cursor.Width).U16(cursor.Height).U16(cursor.Pitch).U16(cursor.HotX).U16(cursor.HotY);
                using (var z = new DeflateStream(p, CompressionLevel.Fastest, true))
                    z.Write(cursor.Pixels, 0, Math.Min(cursor.Pixels.Length, cursor.Pitch * cursor.Height));
                channel.Send(Lane.Control, p);
            }
            if (cursorSent && cursor.Visible == sentVisible && cursor.X == sentX && cursor.Y == sentY) return;
            cursorSent = true; sentVisible = cursor.Visible; sentX = cursor.X; sentY = cursor.Y;
            var m = Packet.Create(Msg.CursorMove, 16);
            m.Bool(sentVisible).I32(sentX + cursor.HotX).I32(sentY + cursor.HotY);
            channel.Send(Lane.Control, m);
        }

        void SendMonitors(IList<ScreenInfo> list, int current)
        {
            string key = current + "";
            foreach (ScreenInfo s in list) key += "|" + s.Width + "x" + s.Height + s.Primary;
            if (key == sentMonitors) return;
            sentMonitors = key;
            var p = Packet.Create(Msg.Monitors);
            ScreenInfo.WriteList(p, list, current);
            channel.Send(Lane.Control, p);
        }

        void SetStatus(HostStatus s, string why = "")
        {
            if (s == status) return;
            status = s;
            var p = Packet.Create(Msg.Status);
            p.U8((int)s).Str(why, 512);
            channel.Send(Lane.Control, p);
        }

        public void Dispose()
        {
            stopping = true;
            link.Wake();
            if (thread != null && Thread.CurrentThread != thread) thread.Join(4000);
        }
    }
}
