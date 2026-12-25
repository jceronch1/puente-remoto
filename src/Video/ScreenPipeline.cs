// Tuberia de imagen del equipo controlado: comparar, convertir a NV12 y codificar, todo en la GPU.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Native;

namespace Puente.Video
{
    public sealed unsafe class ScreenPipeline : IDisposable
    {
        const int RingSize = 8;
        /// <summary>Limite de los codificadores H.264 por hardware mas comunes.</summary>
        const int MaxStreamWidth = 4096, MaxStreamHeight = 2304;

        sealed class Surface { public IntPtr Texture, Y, Uv; }

        readonly Gpu gpu;
        readonly EncodedHandler output;
        public readonly int Width, Height;
        public readonly TileMap Tiles;
        public readonly uint[] ChangedBits;

        IntPtr current, currentSrv, currentRtv, previous, previousSrv, previousRtv;
        IntPtr diffBuffer, diffView, diffStaging;
        IntPtr exactStaging;
        Surface[] ring;
        int ringAt;
        IntPtr planeY, planeYRtv, planeUv, planeUvRtv, stagingY, stagingUv;
        MfEncoder encoder;
        readonly List<string> skipped = new List<string>();
        bool hasPrevious, disposed;
        byte[] rowBuffer = new byte[4096 * 3 + 1];

        public int StreamWidth { get; private set; }
        public int StreamHeight { get; private set; }
        public Codec Codec { get; private set; }
        public int Fps { get; private set; }
        /// <summary>El codificador en uso y, si no es el primero que se eligio, por que no.</summary>
        public string EncoderName
        {
            get { return (encoder == null ? "sin vídeo, solo imagen exacta" : encoder.Name + (encoder.Hardware ? "" : ", con el procesador")) + (skipped.Count == 0 ? "" : ". Falla " + string.Join("; ", skipped)); }
        }
        public bool HardwareEncoder { get { return encoder != null && encoder.Hardware; } }
        /// <summary>Falso si no funciona ningun codificador: la pantalla se envia solo con baldosas exactas.</summary>
        public bool CanEncode { get { return encoder != null; } }
        public bool HasImage { get { return hasPrevious; } }
        public int Pending { get { return encoder == null ? 0 : encoder.Pending; } }
        public int EncoderProgress { get { return encoder == null ? 0 : encoder.Progress; } }
        public IntPtr Target { get { return current; } }
        public IntPtr TargetRtv { get { return currentRtv; } }

        public ScreenPipeline(Gpu gpu, int width, int height, EncodedHandler output)
        {
            this.gpu = gpu; this.output = output;
            Width = width; Height = height;
            Tiles = new TileMap(width, height);
            ChangedBits = new uint[(Tiles.Count + 31) / 32];
            try
            {
                int bind = D3D.BIND_SHADER_RESOURCE | D3D.BIND_RENDER_TARGET;
                current = gpu.Texture(width, height, DxgiFormat.B8G8R8A8_UNORM, bind, D3D.USAGE_DEFAULT, 0);
                previous = gpu.Texture(width, height, DxgiFormat.B8G8R8A8_UNORM, bind, D3D.USAGE_DEFAULT, 0);
                currentSrv = gpu.Srv(current, DxgiFormat.B8G8R8A8_UNORM); currentRtv = gpu.Rtv(current, DxgiFormat.B8G8R8A8_UNORM);
                previousSrv = gpu.Srv(previous, DxgiFormat.B8G8R8A8_UNORM); previousRtv = gpu.Rtv(previous, DxgiFormat.B8G8R8A8_UNORM);

                var bd = new D3D11_BUFFER_DESC();
                bd.ByteWidth = ChangedBits.Length * 4; bd.BindFlags = D3D.BIND_UNORDERED_ACCESS; bd.MiscFlags = D3D.MISC_BUFFER_ALLOW_RAW_VIEWS;
                HR.Check(gpu.Device.CreateBuffer(ref bd, IntPtr.Zero, out diffBuffer), "Búfer de comparación");
                var ud = new D3D11_UNORDERED_ACCESS_VIEW_DESC();
                ud.Format = 39 /* R32_TYPELESS */; ud.ViewDimension = 1; ud.NumElements = ChangedBits.Length; ud.Flags = 1 /* RAW */;
                HR.Check(gpu.Device.CreateUnorderedAccessView(diffBuffer, ref ud, out diffView), "Vista de comparación");
                bd.BindFlags = 0; bd.MiscFlags = 0; bd.Usage = D3D.USAGE_STAGING; bd.CPUAccessFlags = D3D.CPU_READ;
                HR.Check(gpu.Device.CreateBuffer(ref bd, IntPtr.Zero, out diffStaging), "Lectura de comparación");
            }
            catch { Dispose(); throw; }
        }

        /// <summary>
        /// Prepara el codificador. scale permite codificar a menor resolucion en conexiones lentas; el visor
        /// amplia la imagen y las baldosas exactas devuelven la nitidez en cuanto hay calma.
        /// </summary>
        public void Configure(Codec codec, double scale, int fps, int bitrate, bool allowHardware)
        {
            ReleaseEncoder();
            Codec = codec; Fps = fps;
            scale = Math.Min(scale, Math.Min((double)MaxStreamWidth / Width, (double)MaxStreamHeight / Height));
            StreamWidth = Math.Max(128, (int)Math.Round(Width * scale / 2) * 2);
            StreamHeight = Math.Max(128, (int)Math.Round(Height * scale / 2) * 2);

            skipped.Clear();
            if (allowHardware)
                encoder = MfEncoder.Create(gpu, codec, StreamWidth, StreamHeight, fps, bitrate, true, output, skipped);
            if (encoder != null)
            {
                try { CreateRing(); return; }
                catch (NativeException e)
                {
                    gpu.CheckAlive();
                    Log.Warn("La tarjeta no puede preparar imágenes para el codificador: " + e.Message);
                    skipped.Add("«" + encoder.Name + "»: " + e.Message);
                    ReleaseEncoder();
                }
            }

            // Por software: H.264 casi siempre esta disponible; se limita el tamano para no saturar el procesador.
            Codec = Codec.H264;
            double soft = Math.Min(1, Math.Min(1920.0 / StreamWidth, 1200.0 / StreamHeight));
            StreamWidth = (int)Math.Round(StreamWidth * soft / 2) * 2;
            StreamHeight = (int)Math.Round(StreamHeight * soft / 2) * 2;
            Fps = Math.Min(fps, 30);
            encoder = MfEncoder.Create(gpu, Codec.H264, StreamWidth, StreamHeight, Fps, bitrate, false, output, skipped);
            if (encoder != null) CreatePlanes(); else Log.Warn("No funciona ningún codificador: la pantalla se envía sin vídeo");
        }

        void CreateRing()
        {
            ring = new Surface[RingSize];
            for (int i = 0; i < RingSize; i++)
            {
                var s = ring[i] = new Surface();
                try { s.Texture = gpu.Texture(StreamWidth, StreamHeight, DxgiFormat.NV12, D3D.BIND_RENDER_TARGET | D3D.BIND_VIDEO_ENCODER, D3D.USAGE_DEFAULT, 0); }
                catch (NativeException) { s.Texture = gpu.Texture(StreamWidth, StreamHeight, DxgiFormat.NV12, D3D.BIND_RENDER_TARGET, D3D.USAGE_DEFAULT, 0); }
                s.Y = gpu.Rtv(s.Texture, DxgiFormat.R8_UNORM);
                s.Uv = gpu.Rtv(s.Texture, DxgiFormat.R8G8_UNORM);
            }
        }

        void CreatePlanes()
        {
            int w = StreamWidth, h = StreamHeight;
            planeY = gpu.Texture(w, h, DxgiFormat.R8_UNORM, D3D.BIND_RENDER_TARGET, D3D.USAGE_DEFAULT, 0);
            planeUv = gpu.Texture(w / 2, h / 2, DxgiFormat.R8G8_UNORM, D3D.BIND_RENDER_TARGET, D3D.USAGE_DEFAULT, 0);
            planeYRtv = gpu.Rtv(planeY, DxgiFormat.R8_UNORM);
            planeUvRtv = gpu.Rtv(planeUv, DxgiFormat.R8G8_UNORM);
            stagingY = gpu.Texture(w, h, DxgiFormat.R8_UNORM, 0, D3D.USAGE_STAGING, D3D.CPU_READ);
            stagingUv = gpu.Texture(w / 2, h / 2, DxgiFormat.R8G8_UNORM, 0, D3D.USAGE_STAGING, D3D.CPU_READ);
        }

        // ------------------------------------------------------------ comparacion

        /// <summary>Compara la imagen recien capturada con la anterior. Devuelve cuantas baldosas cambian.</summary>
        public int Compare(double now)
        {
            if (!hasPrevious)
            {
                for (int i = 0; i < ChangedBits.Length; i++) ChangedBits[i] = uint.MaxValue;
                Tiles.Changed(ChangedBits, now);
                return Tiles.Count;
            }
            gpu.Ctx.ClearUnorderedAccessViewUint(diffView, new int[4]);
            gpu.SetParams(Tiles.Columns, Width, Height, 0, 0, 0, 0, 0);
            gpu.Compute(gpu.CsDiff, diffView, (Width + 15) / 16, (Height + 15) / 16, currentSrv, previousSrv);
            gpu.Ctx.CopyResource(diffStaging, diffBuffer);
            D3D11_MAPPED_SUBRESOURCE m;
            HR.Check(gpu.Ctx.Map(diffStaging, 0, D3D.MAP_READ, 0, out m), "Leer comparación");
            int changed = 0;
            uint* p = (uint*)m.Data;
            for (int i = 0; i < ChangedBits.Length; i++)
            {
                uint v = p[i];
                ChangedBits[i] = v;
                while (v != 0) { v &= v - 1; changed++; }
            }
            gpu.Ctx.Unmap(diffStaging, 0);
            if (changed > 0) Tiles.Changed(ChangedBits, now);
            return changed;
        }

        /// <summary>La imagen actual pasa a ser la referencia; la siguiente captura se escribira en la otra textura.</summary>
        public void Accept()
        {
            Swap(ref current, ref previous); Swap(ref currentSrv, ref previousSrv); Swap(ref currentRtv, ref previousRtv);
            hasPrevious = true;
        }

        static void Swap(ref IntPtr a, ref IntPtr b) { IntPtr t = a; a = b; b = t; }

        // ------------------------------------------------------------ codificacion

        /// <summary>Codifica la ultima imagen aceptada. Devuelve falso si el codificador esta ocupado.</summary>
        public bool Encode(long time, bool key, int timeoutMs)
        {
            if (encoder == null || !hasPrevious) return false;
            if (ring != null)
            {
                if (encoder.Pending >= RingSize - 2) return false;
                Surface s = ring[ringAt];
                Convert(s.Y, s.Uv);
                gpu.Ctx.Flush();
                if (!encoder.SubmitTexture(s.Texture, time, key, timeoutMs)) { gpu.CheckAlive(); return false; }
                ringAt = (ringAt + 1) % RingSize;
                return true;
            }
            Convert(planeYRtv, planeUvRtv);
            gpu.Ctx.CopyResource(stagingY, planeY);
            gpu.Ctx.CopyResource(stagingUv, planeUv);
            D3D11_MAPPED_SUBRESOURCE my, mu;
            HR.Check(gpu.Ctx.Map(stagingY, 0, D3D.MAP_READ, 0, out my), "Leer luma");
            try
            {
                HR.Check(gpu.Ctx.Map(stagingUv, 0, D3D.MAP_READ, 0, out mu), "Leer croma");
                try { encoder.SubmitPlanes((byte*)my.Data, my.RowPitch, (byte*)mu.Data, mu.RowPitch, time, key); }
                finally { gpu.Ctx.Unmap(stagingUv, 0); }
            }
            finally { gpu.Ctx.Unmap(stagingY, 0); }
            return true;
        }

        void Convert(IntPtr y, IntPtr uv)
        {
            gpu.SetParams(1f / StreamWidth, 1f / StreamHeight, 0, 0, 0, 0, 0, 0);
            gpu.Draw(y, 0, 0, StreamWidth, StreamHeight, gpu.PsLuma, previousSrv);
            gpu.SetParams(2f / StreamWidth, 2f / StreamHeight, 0, 0, 0, 0, 0, 0);
            gpu.Draw(uv, 0, 0, StreamWidth / 2, StreamHeight / 2, gpu.PsChroma, previousSrv);
        }

        /// <summary>Lanza el error si el codificador ha fallado en su propio hilo.</summary>
        public void CheckEncoder() { if (encoder != null) encoder.Check(); }
        public void GiveUpEncoder() { if (encoder != null) encoder.GiveUp(); }
        public void BlameEncoder(Exception e, bool sure) { if (encoder != null) encoder.Blame(e, sure); }

        public void SetMinQp(int qp) { if (encoder != null) encoder.SetMinQp(qp); }
        public void SetBitrate(int bitrate) { if (encoder != null) encoder.SetBitrate(bitrate); }

        // ------------------------------------------------------------ baldosas exactas

        /// <summary>
        /// Escribe las siguientes baldosas quietas comprimidas sin perdida. Devuelve los pixeles escritos (0 si no hay).
        /// </summary>
        public int WriteExact(Packet w, double now, double minAgeMs, int maxTiles)
        {
            return hasPrevious ? WriteExact(w, Tiles.TakeStill(now, minAgeMs, maxTiles)) : 0;
        }

        /// <summary>Escribe los rectangulos indicados de la ultima imagen aceptada.</summary>
        public int WriteExact(Packet w, List<TileRect> rects)
        {
            if (rects.Count == 0) return 0;
            int top = int.MaxValue, bottom = 0;
            foreach (TileRect r in rects) { top = Math.Min(top, r.Y); bottom = Math.Max(bottom, r.Y + r.Height); }

            if (exactStaging == IntPtr.Zero)
                exactStaging = gpu.Texture(Width, Height, DxgiFormat.B8G8R8A8_UNORM, 0, D3D.USAGE_STAGING, D3D.CPU_READ);
            foreach (TileRect r in rects) gpu.CopyRegion(exactStaging, r.X, r.Y, previous, 0, r.X, r.Y, r.Width, r.Height);

            w.U16(rects.Count);
            foreach (TileRect r in rects) w.U16(r.X).U16(r.Y).U16(r.Width).U16(r.Height);
            int pixels = 0;
            D3D11_MAPPED_SUBRESOURCE m;
            HR.Check(gpu.Ctx.Map(exactStaging, 0, D3D.MAP_READ, 0, out m), "Leer pantalla");
            try
            {
                using (var z = new DeflateStream(w, CompressionLevel.Fastest, true))
                using (var b = new BufferedStream(z, 64 * 1024))
                    foreach (TileRect r in rects)
                    {
                        ExactCodec.Filter((byte*)m.Data + r.Y * m.RowPitch + r.X * 4, m.RowPitch, r.Width, r.Height, rowBuffer, b);
                        pixels += r.Width * r.Height;
                    }
            }
            finally { gpu.Ctx.Unmap(exactStaging, 0); }
            return pixels;
        }

        /// <summary>Copia la ultima imagen aceptada (para pruebas).</summary>
        public byte[] ReadImage()
        {
            IntPtr st = gpu.Texture(Width, Height, DxgiFormat.B8G8R8A8_UNORM, 0, D3D.USAGE_STAGING, D3D.CPU_READ);
            try
            {
                gpu.Ctx.CopyResource(st, previous);
                D3D11_MAPPED_SUBRESOURCE m;
                HR.Check(gpu.Ctx.Map(st, 0, D3D.MAP_READ, 0, out m), "Leer imagen");
                var data = new byte[Width * Height * 4];
                for (int y = 0; y < Height; y++) Marshal.Copy(m.Data + y * m.RowPitch, data, y * Width * 4, Width * 4);
                gpu.Ctx.Unmap(st, 0);
                return data;
            }
            finally { Gpu.Release(ref st); }
        }

        // ------------------------------------------------------------ limpieza

        void ReleaseEncoder()
        {
            if (encoder != null)
            {
                // Con el controlador averiado, cerrar el codificador puede no volver nunca: se deja atras en lugar de pararlo todo.
                Thread closing = Util.Start("Cierre del codificador", ThreadPriority.AboveNormal, encoder.Dispose);
                encoder = null;
                if (!closing.Join(3000)) Log.Warn("El codificador no termina de cerrarse");
            }
            if (ring != null)
            {
                foreach (Surface s in ring) if (s != null) { Gpu.Release(ref s.Y); Gpu.Release(ref s.Uv); Gpu.Release(ref s.Texture); }
                ring = null; ringAt = 0;
            }
            Gpu.Release(ref planeYRtv); Gpu.Release(ref planeUvRtv); Gpu.Release(ref planeY); Gpu.Release(ref planeUv);
            Gpu.Release(ref stagingY); Gpu.Release(ref stagingUv);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ReleaseEncoder();
            Gpu.Release(ref diffView); Gpu.Release(ref diffBuffer); Gpu.Release(ref diffStaging); Gpu.Release(ref exactStaging);
            Gpu.Release(ref currentSrv); Gpu.Release(ref currentRtv); Gpu.Release(ref current);
            Gpu.Release(ref previousSrv); Gpu.Release(ref previousRtv); Gpu.Release(ref previous);
        }
    }
}
