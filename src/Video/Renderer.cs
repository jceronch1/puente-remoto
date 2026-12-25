// Dibujo en el visor: junta el video y las baldosas exactas en una imagen y la presenta en la ventana.
using System;
using System.Runtime.InteropServices;
using Puente.Native;

namespace Puente.Video
{
    /// <summary>Que parte de la imagen remota se ve y en que lugar de la ventana.</summary>
    public struct ViewRect
    {
        public int DstX, DstY, DstWidth, DstHeight;
        public int SrcX, SrcY, SrcWidth, SrcHeight;

        /// <summary>Imagen completa centrada, sin deformarla ni ampliarla mas de lo necesario.</summary>
        public static ViewRect Fit(int srcW, int srcH, int winW, int winH)
        {
            var v = new ViewRect();
            if (srcW <= 0 || srcH <= 0 || winW <= 0 || winH <= 0) return v;
            double s = Math.Min((double)winW / srcW, (double)winH / srcH);
            v.DstWidth = Math.Max(1, (int)Math.Round(srcW * s)); v.DstHeight = Math.Max(1, (int)Math.Round(srcH * s));
            v.DstX = (winW - v.DstWidth) / 2; v.DstY = (winH - v.DstHeight) / 2;
            v.SrcWidth = srcW; v.SrcHeight = srcH;
            return v;
        }

        /// <summary>Tamano real (un pixel remoto = un pixel local) con desplazamiento si no cabe.</summary>
        public static ViewRect Actual(int srcW, int srcH, int winW, int winH, double panX, double panY)
        {
            var v = new ViewRect();
            v.DstWidth = v.SrcWidth = Math.Min(srcW, winW); v.DstHeight = v.SrcHeight = Math.Min(srcH, winH);
            v.DstX = (winW - v.DstWidth) / 2; v.DstY = (winH - v.DstHeight) / 2;
            v.SrcX = (int)Math.Round((srcW - v.SrcWidth) * Util.Clamp(panX, 0, 1));
            v.SrcY = (int)Math.Round((srcH - v.SrcHeight) * Util.Clamp(panY, 0, 1));
            return v;
        }
    }

    public sealed unsafe class Renderer : IDisposable
    {
        const int Buffers = 3;
        readonly Gpu gpu;
        readonly IntPtr hwnd;
        IDXGISwapChain1 chain;
        IntPtr backRtv;
        int winWidth, winHeight;

        IntPtr image, imageSrv, imageRtv, mask, maskSrv;
        IntPtr nv12, texY, texUv, srvY, srvUv;
        IntPtr scaled, scaledSrv, scaledRtv, sprite, spriteSrv;
        Viewer.CursorImage spriteImage;
        int scaledWidth, scaledHeight, videoWidth, videoHeight;
        bool videoPlanes, disposed;

        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>hwnd puede ser cero para dibujar sin ventana (pruebas).</summary>
        public Renderer(Gpu gpu, IntPtr hwnd, int width, int height)
        {
            this.gpu = gpu; this.hwnd = hwnd;
            if (hwnd != IntPtr.Zero) CreateChain(Math.Max(8, width), Math.Max(8, height));
        }

        void CreateChain(int width, int height)
        {
            IDXGIAdapter1Base adapter;
            HR.Check(((IDXGIDevice)gpu.Device).GetAdapter(out adapter), "GetAdapter");
            Guid iid = typeof(IDXGIFactory2).GUID;
            IntPtr fp;
            int hr = adapter.GetParent(ref iid, out fp);
            Marshal.ReleaseComObject(adapter);
            HR.Check(hr, "Fábrica DXGI");
            var factory = (IDXGIFactory2)Marshal.GetObjectForIUnknown(fp);
            Marshal.Release(fp);
            try
            {
                hr = -1;
                // 4 = FLIP_DISCARD, 3 = FLIP_SEQUENTIAL, 0 = copia clasica
                foreach (int effect in new[] { 4, 3, 0 })
                {
                    var d = new DXGI_SWAP_CHAIN_DESC1();
                    d.Width = width; d.Height = height; d.Format = DxgiFormat.B8G8R8A8_UNORM; d.SampleCount = 1;
                    d.BufferUsage = 0x20; d.BufferCount = effect == 0 ? 1 : Buffers; d.Scaling = effect == 0 ? 0 : 1; d.SwapEffect = effect;
                    hr = factory.CreateSwapChainForHwnd(gpu.DevicePtr, hwnd, ref d, IntPtr.Zero, IntPtr.Zero, out chain);
                    if (hr >= 0) break;
                }
                HR.Check(hr, "No se pudo dibujar en la ventana");
                factory.MakeWindowAssociation(hwnd, 3);
            }
            finally { Marshal.ReleaseComObject(factory); }
            winWidth = width; winHeight = height;
            OpenBack();
        }

        void OpenBack()
        {
            Guid iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            IntPtr t;
            HR.Check(chain.GetBuffer(0, ref iid, out t), "GetBuffer");
            try { backRtv = gpu.Rtv(t, DxgiFormat.B8G8R8A8_UNORM); }
            finally { Gpu.Release(ref t); }
        }

        public void ResizeWindow(int width, int height)
        {
            width = Math.Max(8, width); height = Math.Max(8, height);
            if (chain == null || (width == winWidth && height == winHeight)) return;
            Gpu.Release(ref backRtv);
            gpu.Ctx.ClearState();
            gpu.Ctx.Flush();
            HR.Check(chain.ResizeBuffers(0, width, height, 0, 0), "ResizeBuffers");
            winWidth = width; winHeight = height;
            OpenBack();
        }

        // ------------------------------------------------------------ imagen remota

        /// <summary>Cambia el tamano del escritorio remoto. Conserva la imagen si no cambia.</summary>
        public void SetDesktop(int width, int height)
        {
            if (width == Width && height == Height && image != IntPtr.Zero) return;
            Gpu.Release(ref imageSrv); Gpu.Release(ref imageRtv); Gpu.Release(ref image);
            Gpu.Release(ref maskSrv); Gpu.Release(ref mask);
            Width = width; Height = height;
            image = gpu.Texture(width, height, DxgiFormat.B8G8R8A8_UNORM, D3D.BIND_SHADER_RESOURCE | D3D.BIND_RENDER_TARGET, D3D.USAGE_DEFAULT, 0);
            imageSrv = gpu.Srv(image, DxgiFormat.B8G8R8A8_UNORM);
            imageRtv = gpu.Rtv(image, DxgiFormat.B8G8R8A8_UNORM);
            gpu.Ctx.ClearRenderTargetView(imageRtv, new[] { 0f, 0f, 0f, 1f });
            int cols = (width + 63) / 64, rows = (height + 63) / 64;
            mask = gpu.Texture(cols, rows, 62 /* R8_UINT */, D3D.BIND_SHADER_RESOURCE, D3D.USAGE_DEFAULT, 0);
            maskSrv = gpu.Srv(mask, 62);
        }

        public void SetMask(byte[] bits)
        {
            int cols = (Width + 63) / 64, rows = (Height + 63) / 64;
            fixed (byte* p = bits) gpu.Upload(mask, 0, 0, cols, rows, (IntPtr)p, cols);
        }

        void PrepareVideo(int width, int height, bool planes)
        {
            if (srvY != IntPtr.Zero && width == videoWidth && height == videoHeight && planes == videoPlanes) return;
            ReleaseVideo();
            videoWidth = width; videoHeight = height; videoPlanes = planes;
            if (planes)
            {
                texY = gpu.Texture(width, height, DxgiFormat.R8_UNORM, D3D.BIND_SHADER_RESOURCE, D3D.USAGE_DEFAULT, 0);
                texUv = gpu.Texture(width / 2, height / 2, DxgiFormat.R8G8_UNORM, D3D.BIND_SHADER_RESOURCE, D3D.USAGE_DEFAULT, 0);
                srvY = gpu.Srv(texY, DxgiFormat.R8_UNORM); srvUv = gpu.Srv(texUv, DxgiFormat.R8G8_UNORM);
            }
            else
            {
                nv12 = gpu.Texture(width, height, DxgiFormat.NV12, D3D.BIND_SHADER_RESOURCE, D3D.USAGE_DEFAULT, 0);
                srvY = gpu.Srv(nv12, DxgiFormat.R8_UNORM); srvUv = gpu.Srv(nv12, DxgiFormat.R8G8_UNORM);
            }
        }

        /// <summary>Pasa a la imagen las baldosas del fotograma que marca la mascara vigente.</summary>
        public void DrawVideo(ref DecodedFrame f, int width, int height)
        {
            if (image == IntPtr.Zero) return;
            PrepareVideo(width, height, f.Texture == IntPtr.Zero);
            if (f.Texture != IntPtr.Zero) gpu.CopyRegion(nv12, 0, 0, f.Texture, f.Subresource, 0, 0, width, height);
            else
            {
                gpu.Upload(texY, 0, 0, width, height, (IntPtr)f.Y, f.Pitch);
                gpu.Upload(texUv, 0, 0, width / 2, height / 2, (IntPtr)f.Uv, f.Pitch);
            }
            gpu.SetParams(1f / Width, 1f / Height, 1, 1, 1, 1, 1f / width, 1f / height);
            gpu.Draw(imageRtv, 0, 0, Width, Height, gpu.PsVideo, srvY, srvUv, maskSrv);
        }

        public void DrawExact(int x, int y, int width, int height, IntPtr bgra, int pitch)
        {
            if (image == IntPtr.Zero || x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > Width || y + height > Height) return;
            gpu.Upload(image, x, y, width, height, bgra, pitch);
        }

        // ------------------------------------------------------------ presentacion

        public void Present(ViewRect v) { Present(v, null, 0, 0); }

        /// <summary>Presenta la imagen y, si pointer no es null, el puntero remoto en (px, py) del escritorio.</summary>
        public void Present(ViewRect v, Viewer.CursorImage pointer, int px, int py)
        {
            if (chain == null) return;
            gpu.Ctx.ClearRenderTargetView(backRtv, new[] { 0.055f, 0.063f, 0.075f, 1f });
            if (image != IntPtr.Zero && v.DstWidth > 0 && v.DstHeight > 0)
            {
                if (v.DstWidth == v.SrcWidth && v.DstHeight == v.SrcHeight)
                {
                    gpu.SetParams(v.DstX, v.DstY, v.SrcX, v.SrcY, 0, 0, 0, 0);
                    gpu.Draw(backRtv, v.DstX, v.DstY, v.DstWidth, v.DstHeight, gpu.PsCopy, imageSrv);
                }
                else
                {
                    PrepareScaled(v.DstWidth, v.SrcHeight);
                    gpu.SetParams(0, (float)v.SrcWidth / v.DstWidth, Width, 0, v.SrcX, v.SrcY, 0, 0);
                    gpu.Draw(scaledRtv, 0, 0, v.DstWidth, v.SrcHeight, gpu.PsScale, imageSrv);
                    gpu.SetParams(v.DstY, (float)v.SrcHeight / v.DstHeight, v.SrcHeight, 1, 0, -v.DstX, 0, 0);
                    gpu.Draw(backRtv, v.DstX, v.DstY, v.DstWidth, v.DstHeight, gpu.PsScale, scaledSrv);
                }
                if (pointer != null) DrawPointer(v, pointer, px, py);
            }
            int hr = chain.Present(0, 0);
            if (hr == HR.DXGI_ERROR_DEVICE_REMOVED || hr == HR.DXGI_ERROR_DEVICE_RESET) gpu.CheckAlive();
            HR.Check(hr, "Present");
        }

        void DrawPointer(ViewRect v, Viewer.CursorImage c, int px, int py)
        {
            if (spriteImage != c)
            {
                Gpu.Release(ref spriteSrv); Gpu.Release(ref sprite);
                sprite = gpu.Texture(c.Width, c.Height, DxgiFormat.B8G8R8A8_UNORM, D3D.BIND_SHADER_RESOURCE, D3D.USAGE_DEFAULT, 0);
                spriteSrv = gpu.Srv(sprite, DxgiFormat.B8G8R8A8_UNORM);
                fixed (byte* p = c.Bgra) gpu.Upload(sprite, 0, 0, c.Width, c.Height, (IntPtr)p, c.Width * 4);
                spriteImage = c;
            }
            float sx = (float)v.DstWidth / v.SrcWidth, sy = (float)v.DstHeight / v.SrcHeight;
            float x = v.DstX + (px - c.HotX - v.SrcX) * sx, y = v.DstY + (py - c.HotY - v.SrcY) * sy, w = c.Width * sx, h = c.Height * sy;
            gpu.SetParams(x, y, 1 / w, 1 / h, 0, 0, 0, 0);
            gpu.DrawBlended(backRtv, x, y, w, h, gpu.PsSprite, spriteSrv);
        }

        void PrepareScaled(int width, int height)
        {
            if (scaled != IntPtr.Zero && scaledWidth == width && scaledHeight == height) return;
            Gpu.Release(ref scaledSrv); Gpu.Release(ref scaledRtv); Gpu.Release(ref scaled);
            scaledWidth = width; scaledHeight = height;
            scaled = gpu.Texture(width, height, DxgiFormat.R16G16B16A16_FLOAT, D3D.BIND_SHADER_RESOURCE | D3D.BIND_RENDER_TARGET, D3D.USAGE_DEFAULT, 0);
            scaledSrv = gpu.Srv(scaled, DxgiFormat.R16G16B16A16_FLOAT);
            scaledRtv = gpu.Rtv(scaled, DxgiFormat.R16G16B16A16_FLOAT);
        }

        /// <summary>Copia la imagen remota tal como la tiene el visor (pruebas y captura de pantalla).</summary>
        public byte[] ReadImage()
        {
            if (image == IntPtr.Zero) return null;
            IntPtr st = gpu.Texture(Width, Height, DxgiFormat.B8G8R8A8_UNORM, 0, D3D.USAGE_STAGING, D3D.CPU_READ);
            try
            {
                gpu.Ctx.CopyResource(st, image);
                D3D11_MAPPED_SUBRESOURCE m;
                HR.Check(gpu.Ctx.Map(st, 0, D3D.MAP_READ, 0, out m), "Leer imagen");
                var data = new byte[Width * Height * 4];
                for (int y = 0; y < Height; y++) Marshal.Copy(m.Data + y * m.RowPitch, data, y * Width * 4, Width * 4);
                gpu.Ctx.Unmap(st, 0);
                return data;
            }
            finally { Gpu.Release(ref st); }
        }

        void ReleaseVideo()
        {
            Gpu.Release(ref srvY); Gpu.Release(ref srvUv); Gpu.Release(ref nv12); Gpu.Release(ref texY); Gpu.Release(ref texUv);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ReleaseVideo();
            Gpu.Release(ref scaledSrv); Gpu.Release(ref scaledRtv); Gpu.Release(ref scaled);
            Gpu.Release(ref imageSrv); Gpu.Release(ref imageRtv); Gpu.Release(ref image);
            Gpu.Release(ref maskSrv); Gpu.Release(ref mask); Gpu.Release(ref backRtv);
            Gpu.Release(ref spriteSrv); Gpu.Release(ref sprite);
            if (chain != null) { gpu.Ctx.ClearState(); gpu.Ctx.Flush(); Marshal.ReleaseComObject(chain); chain = null; }
        }
    }
}
