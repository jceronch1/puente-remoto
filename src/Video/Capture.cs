// Captura de pantalla: DXGI Desktop Duplication (por GPU) con GDI como alternativa.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Puente.Native;

namespace Puente.Video
{
    public enum CaptureResult { Timeout, CursorOnly, Image, Lost }

    /// <summary>Estado del puntero del equipo remoto. ShapeSerial cambia cada vez que cambia la forma.</summary>
    public sealed class CursorState
    {
        public bool Visible;
        public int X, Y;
        public int ShapeSerial;
        public int Type, Width, Height, Pitch, HotX, HotY;
        public byte[] Pixels = new byte[0];
    }

    public sealed class MonitorInfo
    {
        public string Device;
        public string Label;
        public RECT Bounds;
        public bool Primary;
        public int Rotation;
    }

    public interface ICapture : IDisposable
    {
        int Width { get; }
        int Height { get; }
        string Name { get; }
        /// <summary>Espera un cambio y, si lo hay, copia la imagen completa y derecha en target.</summary>
        CaptureResult Next(IntPtr target, IntPtr targetRtv, int timeoutMs, CursorState cursor);
    }

    public static class Monitors
    {
        /// <summary>Lista los monitores activos; el principal va primero y el resto de izquierda a derecha.</summary>
        public static List<MonitorInfo> List()
        {
            var list = new List<MonitorInfo>();
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr mon, IntPtr dc, ref RECT r, IntPtr data)
            {
                var mi = new Win32.MONITORINFOEX();
                mi.Size = Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (Win32.GetMonitorInfo(mon, ref mi))
                {
                    var m = new MonitorInfo();
                    m.Device = mi.Device; m.Bounds = mi.Monitor; m.Primary = (mi.Flags & 1) != 0;
                    list.Add(m);
                }
                return true;
            }, IntPtr.Zero);
            list.Sort(delegate(MonitorInfo a, MonitorInfo b)
            {
                if (a.Primary != b.Primary) return a.Primary ? -1 : 1;
                int c = a.Bounds.Left.CompareTo(b.Bounds.Left);
                return c != 0 ? c : a.Bounds.Top.CompareTo(b.Bounds.Top);
            });
            for (int i = 0; i < list.Count; i++)
                list[i].Label = "Pantalla " + (i + 1) + " · " + list[i].Bounds.Width + " × " + list[i].Bounds.Height;
            return list;
        }

        /// <summary>Busca la salida DXGI de un monitor y el adaptador al que esta conectada.</summary>
        public static bool FindOutput(string device, out IDXGIAdapter1 adapter, out IDXGIOutput1 output, out DXGI_OUTPUT_DESC desc)
        {
            adapter = null; output = null; desc = new DXGI_OUTPUT_DESC();
            Guid iid = typeof(IDXGIFactory1).GUID;
            IntPtr fp;
            if (D3D.CreateDXGIFactory1(ref iid, out fp) < 0) return false;
            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(fp);
            Marshal.Release(fp);
            try
            {
                for (int a = 0; ; a++)
                {
                    IDXGIAdapter1 ad;
                    if (factory.EnumAdapters1(a, out ad) < 0) return false;
                    for (int o = 0; ; o++)
                    {
                        IDXGIOutput1 ou;
                        if (ad.EnumOutputs(o, out ou) < 0) break;
                        DXGI_OUTPUT_DESC d;
                        if (ou.GetDesc(out d) >= 0 && d.AttachedToDesktop != 0 && string.Equals(d.DeviceName, device, StringComparison.OrdinalIgnoreCase))
                        {
                            adapter = ad; output = ou; desc = d;
                            return true;
                        }
                        Marshal.ReleaseComObject(ou);
                    }
                    Marshal.ReleaseComObject(ad);
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
    }

    /// <summary>Captura con Desktop Duplication: el sistema avisa de cada cambio y la imagen nunca sale de la GPU.</summary>
    public sealed unsafe class DxgiCapture : ICapture
    {
        static readonly Guid iidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        readonly Gpu gpu;
        readonly DXGI_OUTPUT_DESC desc;
        IDXGIOutputDuplication dup;
        IntPtr rotateTex, rotateSrv;
        readonly int width, height, srcWidth, srcHeight, rotation;
        bool holding, first = true;

        public int Width { get { return width; } }
        public int Height { get { return height; } }
        public string Name { get { return "DXGI"; } }
        /// <summary>El escritorio se compone en memoria del sistema (equipos sin GPU): ahi DXGI puede dar imagenes a medio dibujar.</summary>
        public readonly bool SystemMemory;

        public DxgiCapture(Gpu gpu, IDXGIOutput1 output, DXGI_OUTPUT_DESC desc)
        {
            this.gpu = gpu; this.desc = desc;
            HR.Check(output.DuplicateOutput(gpu.DevicePtr, out dup), "No se pudo capturar la pantalla");
            DXGI_OUTDUPL_DESC dd;
            dup.GetDesc(out dd);
            rotation = dd.Rotation;
            SystemMemory = dd.DesktopImageInSystemMemory != 0;
            // Las coordenadas del escritorio describen la imagen derecha; la textura llega sin girar.
            width = desc.DesktopCoordinates.Width; height = desc.DesktopCoordinates.Height;
            bool swap = rotation == 2 || rotation == 4;
            srcWidth = swap ? height : width; srcHeight = swap ? width : height;
        }

        public CaptureResult Next(IntPtr target, IntPtr targetRtv, int timeoutMs, CursorState cursor)
        {
            if (holding) { holding = false; if (dup.ReleaseFrame() == HR.DXGI_ERROR_ACCESS_LOST) return CaptureResult.Lost; }

            DXGI_OUTDUPL_FRAME_INFO info;
            IntPtr resource;
            int hr = dup.AcquireNextFrame(timeoutMs, out info, out resource);
            if (hr == HR.DXGI_ERROR_WAIT_TIMEOUT) return CaptureResult.Timeout;
            if (hr == HR.DXGI_ERROR_ACCESS_LOST || hr == HR.E_ACCESSDENIED || hr == HR.DXGI_ERROR_SESSION_DISCONNECTED || hr == HR.E_INVALIDARG)
                return CaptureResult.Lost;
            HR.Check(hr, "AcquireNextFrame");
            holding = true;

            IntPtr texture = IntPtr.Zero;
            try
            {
                var result = CaptureResult.Timeout;
                if (info.LastMouseUpdateTime != 0)
                {
                    cursor.Visible = info.PointerVisible != 0;
                    if (cursor.Visible) { cursor.X = info.PointerPosition.X; cursor.Y = info.PointerPosition.Y; }
                    if (info.PointerShapeBufferSize > 0) ReadShape(info.PointerShapeBufferSize, cursor);
                    result = CaptureResult.CursorOnly;
                }
                if (info.LastPresentTime != 0 || first)
                {
                    first = false;
                    Guid iid = iidTexture;
                    HR.Check(Marshal.QueryInterface(resource, ref iid, out texture), "Textura del escritorio");
                    if (rotation <= 1) gpu.Ctx.CopyResource(target, texture);
                    else Rotate(texture, targetRtv);
                    result = CaptureResult.Image;
                }
                return result;
            }
            finally
            {
                Gpu.Release(ref texture);
                Gpu.Release(ref resource);
            }
        }

        void Rotate(IntPtr texture, IntPtr rtv)
        {
            if (rotateTex == IntPtr.Zero)
            {
                rotateTex = gpu.Texture(srcWidth, srcHeight, DxgiFormat.B8G8R8A8_UNORM, D3D.BIND_SHADER_RESOURCE, D3D.USAGE_DEFAULT, 0);
                rotateSrv = gpu.Srv(rotateTex, DxgiFormat.B8G8R8A8_UNORM);
            }
            gpu.Ctx.CopyResource(rotateTex, texture);
            gpu.SetParams(rotation, srcWidth, srcHeight, 0, 0, 0, 0, 0);
            gpu.Draw(rtv, 0, 0, width, height, gpu.PsRotate, rotateSrv);
        }

        void ReadShape(int size, CursorState cursor)
        {
            var data = new byte[size];
            DXGI_OUTDUPL_POINTER_SHAPE_INFO si;
            int required;
            fixed (byte* p = data)
                if (dup.GetFramePointerShape(size, (IntPtr)p, out required, out si) < 0) return;
            cursor.Type = si.Type; cursor.Width = si.Width; cursor.Height = si.Height; cursor.Pitch = si.Pitch;
            cursor.HotX = si.HotSpot.X; cursor.HotY = si.HotSpot.Y;
            cursor.Pixels = data;
            cursor.ShapeSerial++;
        }

        public void Dispose()
        {
            Gpu.Release(ref rotateSrv); Gpu.Release(ref rotateTex);
            if (dup != null)
            {
                if (holding) dup.ReleaseFrame();
                Marshal.ReleaseComObject(dup);
                dup = null;
            }
        }
    }

    /// <summary>Captura clasica con GDI. Mas lenta, pero funciona donde DXGI no puede (sesiones remotas, equipos sin GPU).</summary>
    public sealed unsafe class GdiCapture : ICapture
    {
        const int IntervalMs = 40;
        readonly Gpu gpu;
        readonly RECT bounds;
        IntPtr memDc, bitmap, oldBitmap, bits;
        double nextAt;
        IntPtr lastCursor;

        public int Width { get { return bounds.Width; } }
        public int Height { get { return bounds.Height; } }
        public string Name { get { return "GDI"; } }

        public GdiCapture(Gpu gpu, RECT bounds)
        {
            this.gpu = gpu; this.bounds = bounds;
            IntPtr screen = Win32.GetDC(IntPtr.Zero);
            try
            {
                memDc = Win32.CreateCompatibleDC(screen);
                var bi = new Win32.BITMAPINFOHEADER();
                bi.Size = Marshal.SizeOf(typeof(Win32.BITMAPINFOHEADER));
                bi.Width = Width; bi.Height = -Height; bi.Planes = 1; bi.BitCount = 32;
                bitmap = Win32.CreateDIBSection(memDc, ref bi, 0, out bits, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero) throw new NativeException("CreateDIBSection", Marshal.GetHRForLastWin32Error());
                oldBitmap = Win32.SelectObject(memDc, bitmap);
            }
            finally { Win32.ReleaseDC(IntPtr.Zero, screen); }
        }

        public CaptureResult Next(IntPtr target, IntPtr targetRtv, int timeoutMs, CursorState cursor)
        {
            double wait = nextAt - Clock.Ms;
            if (wait > timeoutMs) { System.Threading.Thread.Sleep(timeoutMs); return CaptureResult.Timeout; }
            if (wait > 0) System.Threading.Thread.Sleep((int)Math.Ceiling(wait));
            nextAt = Clock.Ms + IntervalMs;

            // Se vuelve a pedir el contexto cada vez: al cambiar de escritorio (bloqueo, UAC) el anterior deja de servir.
            IntPtr screen = Win32.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return CaptureResult.Lost;
            bool ok = Win32.BitBlt(memDc, 0, 0, Width, Height, screen, bounds.Left, bounds.Top, 0x00CC0020 | 0x40000000);
            Win32.ReleaseDC(IntPtr.Zero, screen);
            if (!ok) return CaptureResult.Lost;
            Win32.GdiFlush();
            gpu.Upload(target, 0, 0, Width, Height, bits, Width * 4);
            ReadCursor(cursor);
            return CaptureResult.Image;
        }

        void ReadCursor(CursorState cursor)
        {
            var ci = new Win32.CURSORINFO();
            ci.Size = Marshal.SizeOf(typeof(Win32.CURSORINFO));
            if (!Win32.GetCursorInfo(ref ci)) return;
            cursor.Visible = (ci.Flags & 1) != 0;
            if (ci.Cursor != lastCursor && ci.Cursor != IntPtr.Zero && cursor.Visible)
            {
                lastCursor = ci.Cursor;
                CursorReader.Read(ci.Cursor, cursor);
            }
            cursor.X = ci.Position.X - bounds.Left - cursor.HotX;
            cursor.Y = ci.Position.Y - bounds.Top - cursor.HotY;
        }

        public void Dispose()
        {
            if (oldBitmap != IntPtr.Zero) Win32.SelectObject(memDc, oldBitmap);
            if (bitmap != IntPtr.Zero) Win32.DeleteObject(bitmap);
            if (memDc != IntPtr.Zero) Win32.DeleteDC(memDc);
            oldBitmap = bitmap = memDc = IntPtr.Zero;
        }
    }

    /// <summary>Lee la forma de un cursor de Windows en el mismo formato que entrega DXGI.</summary>
    public static unsafe class CursorReader
    {
        public static bool Read(IntPtr hCursor, CursorState cursor)
        {
            Win32.ICONINFO ii;
            if (!Win32.GetIconInfo(hCursor, out ii)) return false;
            IntPtr dc = Win32.CreateCompatibleDC(IntPtr.Zero);
            try
            {
                Win32.BITMAP bm;
                IntPtr main = ii.Color != IntPtr.Zero ? ii.Color : ii.Mask;
                if (Win32.GetObject(main, Marshal.SizeOf(typeof(Win32.BITMAP)), out bm) == 0) return false;
                int w = bm.Width, h = ii.Color != IntPtr.Zero ? bm.Height : bm.Height / 2;
                if (w <= 0 || h <= 0 || w > 512 || h > 512) return false;

                if (ii.Color == IntPtr.Zero)
                {
                    int pitch = ((w + 31) / 32) * 4;
                    var px = ReadBits(dc, ii.Mask, w, h * 2, 1, pitch);
                    if (px == null) return false;
                    cursor.Type = 1; cursor.Pitch = pitch; cursor.Height = h * 2; cursor.Pixels = px;
                }
                else
                {
                    var px = ReadBits(dc, ii.Color, w, h, 32, w * 4);
                    if (px == null) return false;
                    bool alpha = false;
                    for (int i = 3; i < px.Length && !alpha; i += 4) alpha = px[i] != 0;
                    cursor.Type = 2;
                    if (!alpha)
                    {
                        // Sin canal alfa: la transparencia esta en la mascara, igual que el tipo 4 de DXGI.
                        int mp = ((w + 31) / 32) * 4;
                        var mask = ReadBits(dc, ii.Mask, w, h, 1, mp);
                        if (mask == null) return false;
                        for (int y = 0; y < h; y++)
                            for (int x = 0; x < w; x++)
                                px[(y * w + x) * 4 + 3] = (byte)((mask[y * mp + (x >> 3)] & (0x80 >> (x & 7))) != 0 ? 0xFF : 0);
                        cursor.Type = 4;
                    }
                    cursor.Pitch = w * 4; cursor.Height = h; cursor.Pixels = px;
                }
                cursor.Width = w; cursor.HotX = ii.HotX; cursor.HotY = ii.HotY;
                cursor.ShapeSerial++;
                return true;
            }
            finally
            {
                Win32.DeleteDC(dc);
                if (ii.Color != IntPtr.Zero) Win32.DeleteObject(ii.Color);
                if (ii.Mask != IntPtr.Zero) Win32.DeleteObject(ii.Mask);
            }
        }

        static byte[] ReadBits(IntPtr dc, IntPtr bitmap, int w, int h, int bpp, int pitch)
        {
            var data = new byte[pitch * h];
            byte* info = stackalloc byte[40 + 1024];
            for (int i = 0; i < 40 + 1024; i++) info[i] = 0;
            var bi = (Win32.BITMAPINFOHEADER*)info;
            bi->Size = 40; bi->Width = w; bi->Height = -h; bi->Planes = 1; bi->BitCount = (short)bpp;
            fixed (byte* p = data)
                return Win32.GetDIBits(dc, bitmap, 0, h, (IntPtr)p, (IntPtr)info, 0) != 0 ? data : null;
        }
    }

    /// <summary>Imagen sintetica con texto, degradados y movimiento. Se usa en las pruebas para no capturar la pantalla real.</summary>
    public sealed unsafe class PatternCapture : ICapture
    {
        readonly Gpu gpu;
        readonly int width, height;
        readonly byte[] pixels;
        readonly double intervalMs;
        double nextAt;
        int step;
        /// <summary>Si es falso, la imagen queda quieta.</summary>
        public volatile bool Moving = true;
        /// <summary>Cambia toda la imagen en cada paso (caso peor para la red).</summary>
        public volatile bool Noise;
        /// <summary>Filas que avanza la pagina en cada paso, como al girar la rueda del raton.</summary>
        public volatile int Scroll;
        byte[] page; int row;
        volatile bool dirty = true;

        public int Width { get { return width; } }
        public int Height { get { return height; } }
        public string Name { get { return "Patrón"; } }
        public byte[] Pixels { get { return pixels; } }

        public PatternCapture(Gpu gpu, int width, int height, double fps)
        {
            this.gpu = gpu; this.width = width; this.height = height;
            intervalMs = 1000.0 / fps;
            pixels = new byte[width * height * 4];
            DrawBase(0);
        }

        /// <summary>Cambia toda la pantalla por otra con distinto texto, como al cambiar de ventana.</summary>
        public void NextScene() { DrawBase(++scene); dirty = true; }
        int scene;

        /// <summary>Escribe una letra, como quien teclea en un editor.</summary>
        public void Type()
        {
            int x0 = 40 + typed % 100 * 9, y0 = 60 + typed / 100 % 20 * 18; typed++;
            fixed (byte* p = pixels)
                for (int y = 0; y < 14; y++)
                    for (int x = 0; x < 9; x++)
                        *(int*)(p + ((y0 + y) * width + x0 + x) * 4) = unchecked((int)0xFF000000) | ((x * 7 + y * 3 + typed) % 4 == 0 ? 0x101010 : 0xFFFFFF);
            dirty = true;
        }
        int typed;

        void DrawBase(int seed)
        {
            var rnd = new Random(7 + seed);
            fixed (byte* p = pixels)
            {
                for (int y = 0; y < height; y++)
                {
                    byte* r = p + y * width * 4;
                    for (int x = 0; x < width; x++, r += 4)
                    {
                        // Arriba, interfaz clara con "texto"; abajo a la derecha, degradado de color.
                        bool photo = x > width * 2 / 3 && y > height / 2;
                        if (photo) { r[0] = (byte)(x * 255 / width); r[1] = (byte)(y * 255 / height); r[2] = (byte)((x + y + seed * 40) & 255); }
                        else { r[0] = 250; r[1] = 248; r[2] = 246; }
                        r[3] = 255;
                    }
                }
                for (int line = 0; line < height / 18; line++)
                {
                    int y0 = 6 + line * 18, x = 12;
                    int color = line % 7 == 3 ? 0x1030C0 : line % 7 == 5 ? 0xB02010 : 0x202020;
                    int limit = y0 > height / 2 ? width * 2 / 3 - 20 : width - 20;
                    while (x < limit)
                    {
                        int glyph = rnd.Next(1 << 30);
                        if (rnd.Next(6) != 0)
                            for (int gy = 0; gy < 10 && y0 + gy < height; gy++)
                                for (int gx = 0; gx < 6; gx++)
                                    if (((glyph >> ((gy / 2 * 6 + gx) % 30)) & 1) != 0)
                                        *(int*)(p + ((y0 + gy) * width + x + gx) * 4) = unchecked((int)0xFF000000) | color;
                        x += 8;
                    }
                }
            }
        }

        public void Touch() { dirty = true; }
        /// <summary>La captura se pierde, como al cambiar la resolucion: hay que abrir otra.</summary>
        public volatile bool Lose;

        public CaptureResult Next(IntPtr target, IntPtr targetRtv, int timeoutMs, CursorState cursor)
        {
            double limit = Clock.Ms + timeoutMs;
            while (true)
            {
                if (Lose) return CaptureResult.Lost;
                double now = Clock.Ms;
                if ((Moving || Noise || Scroll != 0 || dirty) && now >= nextAt) break;
                if (now >= limit) return CaptureResult.Timeout;
                System.Threading.Thread.Sleep(1);
            }
            nextAt = Math.Max(nextAt + intervalMs, Clock.Ms - intervalMs);
            dirty = false;
            if (Noise) DrawNoise(); else if (Scroll != 0) DrawScroll(Scroll); else if (Moving) DrawBox();
            fixed (byte* p = pixels) gpu.Upload(target, 0, 0, width, height, (IntPtr)p, width * 4);
            step++;
            return CaptureResult.Image;
        }

        // Un bloque de color que recorre la zona central, como una ventana arrastrada.
        void DrawBox()
        {
            int w = width / 4, h = height / 4;
            int x0 = (int)((Math.Sin(step * 0.05) * 0.5 + 0.5) * (width - w)), y0 = height / 3;
            fixed (byte* p = pixels)
                for (int y = y0; y < y0 + h; y++)
                {
                    int* r = (int*)(p + (y * width + x0) * 4);
                    for (int x = 0; x < w; x++) r[x] = unchecked((int)0xFF000000) | ((x * 200 / w) << 16) | ((y & 31) * 6 << 8) | ((step * 3) & 255);
                }
        }

        // Tres pantallas distintas, una detras de otra, que pasan en bucle.
        void DrawScroll(int rows)
        {
            int size = width * height * 4;
            if (page == null) { page = new byte[size * 3]; for (int i = 0; i < 3; i++) { DrawBase(100 + i); Buffer.BlockCopy(pixels, 0, page, size * i, size); } }
            row = (row + rows) % (height * 3);
            int first = Math.Min(size, page.Length - row * width * 4);
            Buffer.BlockCopy(page, row * width * 4, pixels, 0, first);
            if (first < size) Buffer.BlockCopy(page, 0, pixels, first, size - first);
        }

        void DrawNoise()
        {
            uint s = (uint)(step * 2654435761u) | 1;
            fixed (byte* p = pixels)
            {
                int* q = (int*)p;
                int n = width * height;
                for (int i = 0; i < n; i++) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; q[i] = unchecked((int)(s | 0xFF000000)); }
            }
        }

        public void Dispose() { }
    }
}
