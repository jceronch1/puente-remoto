// Dispositivo Direct3D 11 con los shaders de Puente y ayudas para crear recursos.
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Puente.Native;

namespace Puente.Video
{
    /// <summary>
    /// Un dispositivo grafico y su contexto. Solo debe usarse desde un hilo a la vez; Media Foundation
    /// comparte el contexto y por eso se activa la proteccion multihilo.
    /// </summary>
    public sealed unsafe class Gpu : IDisposable
    {
        public ID3D11Device Device;
        public ID3D11DeviceContext Ctx;
        public IntPtr DevicePtr;
        public IntPtr ManagerPtr;
        public string Name = "";
        public int VendorId;
        public long Luid;
        public bool Software;

        IMFDXGIDeviceManager manager;
        IntPtr contextPtr, vsFull, sampler, constants, blend;
        public IntPtr PsRotate, PsLuma, PsChroma, PsVideo, PsCopy, PsScale, PsSprite, CsDiff;

        static readonly IntPtr[] none4 = new IntPtr[4];
        readonly IntPtr[] one = new IntPtr[1];
        bool disposed;

        /// <summary>Crea el dispositivo sobre el adaptador indicado, el predeterminado o el renderizador por software (WARP).</summary>
        public static Gpu Create(IDXGIAdapter1 adapter, bool software)
        {
            var gpu = new Gpu();
            try { gpu.Init(adapter, software); return gpu; }
            catch { gpu.Dispose(); throw; }
        }

        /// <summary>Intenta la tarjeta grafica y, si no se puede, recurre al renderizador por software.</summary>
        public static Gpu CreateBest()
        {
            try { return Create(null, false); }
            catch (Exception e) { Log.Warn("Sin aceleración gráfica: " + e.Message); return Create(null, true); }
        }

        void Init(IDXGIAdapter1 adapter, bool software)
        {
            MF.Startup();
            IntPtr adapterPtr = adapter != null ? Marshal.GetComInterfaceForObject(adapter, typeof(IDXGIAdapter1)) : IntPtr.Zero;
            try
            {
                int type = adapter != null ? 0 : (software ? 5 : 1);
                int[] levels = { 0xb100, 0xb000 };
                int level, hr = -1;
                // Con soporte de video primero; WARP y algunos controladores no lo ofrecen.
                foreach (int flags in new[] { 0x20 | 0x800, 0x20 })
                {
                    hr = D3D.D3D11CreateDevice(adapterPtr, type, IntPtr.Zero, flags, levels, levels.Length, 7, out DevicePtr, out level, out contextPtr);
                    if (hr == HR.E_INVALIDARG)
                        hr = D3D.D3D11CreateDevice(adapterPtr, type, IntPtr.Zero, flags, new[] { 0xb000 }, 1, 7, out DevicePtr, out level, out contextPtr);
                    if (hr >= 0) break;
                }
                HR.Check(hr, "No se pudo iniciar Direct3D 11");
            }
            finally { if (adapterPtr != IntPtr.Zero) Marshal.Release(adapterPtr); }

            Device = (ID3D11Device)Marshal.GetObjectForIUnknown(DevicePtr);
            Ctx = (ID3D11DeviceContext)Marshal.GetObjectForIUnknown(contextPtr);
            Software = software;
            ((ID3D10Multithread)Device).SetMultithreadProtected(1);
            ReadAdapterInfo();

            int token;
            if (MF.MFCreateDXGIDeviceManager(out token, out manager) >= 0 && manager.ResetDevice(DevicePtr, token) >= 0)
                ManagerPtr = Marshal.GetComInterfaceForObject(manager, typeof(IMFDXGIDeviceManager));

            CompileShaders();

            var sd = new D3D11_SAMPLER_DESC();
            sd.Filter = 0x14;                       // MIN_MAG_LINEAR_MIP_POINT
            sd.AddressU = sd.AddressV = sd.AddressW = 3; // CLAMP
            sd.ComparisonFunc = 1; sd.MaxAnisotropy = 1; sd.MaxLOD = float.MaxValue;
            HR.Check(Device.CreateSamplerState(ref sd, out sampler), "CreateSamplerState");

            var bd = new D3D11_BUFFER_DESC();
            bd.ByteWidth = 32; bd.BindFlags = D3D.BIND_CONSTANT_BUFFER;
            HR.Check(Device.CreateBuffer(ref bd, IntPtr.Zero, out constants), "CreateBuffer");

            // Mezcla con alfa premultiplicada: activa, UNO, 1-ALFA, SUMA (color y alfa), escribir todo.
            int* b = stackalloc int[66];
            for (int i = 0; i < 66; i++) b[i] = 0;
            b[2] = 1; b[3] = 2; b[4] = 6; b[5] = 1; b[6] = 2; b[7] = 6; b[8] = 1; b[9] = 0x0F;
            HR.Check(Device.CreateBlendState((IntPtr)b, out blend), "CreateBlendState");
        }

        void ReadAdapterInfo()
        {
            IDXGIAdapter1Base a = null;
            try
            {
                if (((IDXGIDevice)Device).GetAdapter(out a) < 0) return;
                DXGI_ADAPTER_DESC1 d;
                var a1 = a as IDXGIAdapter1;
                if (a1 != null && a1.GetDesc1(out d) >= 0) { Name = d.Description; VendorId = d.VendorId; Luid = d.AdapterLuid; }
            }
            finally { if (a != null) Marshal.ReleaseComObject(a); }
        }

        // ------------------------------------------------------------ shaders

        void CompileShaders()
        {
            byte[] src = ReadResource("shaders.hlsl");
            vsFull = Compile(src, "VsFull", "vs_5_0", 0);
            PsRotate = Compile(src, "PsRotate", "ps_5_0", 1);
            PsLuma = Compile(src, "PsLuma", "ps_5_0", 1);
            PsChroma = Compile(src, "PsChroma", "ps_5_0", 1);
            PsVideo = Compile(src, "PsVideo", "ps_5_0", 1);
            PsCopy = Compile(src, "PsCopy", "ps_5_0", 1);
            PsScale = Compile(src, "PsScale", "ps_5_0", 1);
            PsSprite = Compile(src, "PsSprite", "ps_5_0", 1);
            CsDiff = Compile(src, "CsDiff", "cs_5_0", 2);
        }

        IntPtr Compile(byte[] src, string entry, string target, int kind)
        {
            ID3DBlob code, errors;
            int hr = D3D.D3DCompile(src, (IntPtr)src.Length, entry, IntPtr.Zero, IntPtr.Zero, entry, target, 1 << 15, 0, out code, out errors);
            if (hr < 0)
            {
                string msg = errors != null ? Marshal.PtrToStringAnsi(errors.GetBufferPointer()) : "";
                throw new NativeException("Shader " + entry + ": " + msg, hr);
            }
            IntPtr s, p = code.GetBufferPointer(), n = code.GetBufferSize();
            if (kind == 0) hr = Device.CreateVertexShader(p, n, IntPtr.Zero, out s);
            else if (kind == 1) hr = Device.CreatePixelShader(p, n, IntPtr.Zero, out s);
            else hr = Device.CreateComputeShader(p, n, IntPtr.Zero, out s);
            Marshal.ReleaseComObject(code);
            if (errors != null) Marshal.ReleaseComObject(errors);
            HR.Check(hr, "Crear shader " + entry);
            return s;
        }

        public static byte[] ReadResource(string name)
        {
            using (Stream s = typeof(Gpu).Assembly.GetManifestResourceStream(name))
            {
                if (s == null) throw new FileNotFoundException("Falta el recurso " + name);
                var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        // ------------------------------------------------------------ recursos

        public IntPtr Texture(int width, int height, int format, int bind, int usage, int cpu)
        {
            var d = new D3D11_TEXTURE2D_DESC();
            d.Width = width; d.Height = height; d.MipLevels = 1; d.ArraySize = 1; d.Format = format; d.SampleCount = 1;
            d.Usage = usage; d.BindFlags = bind; d.CPUAccessFlags = cpu;
            IntPtr t;
            HR.Check(Device.CreateTexture2D(ref d, IntPtr.Zero, out t), "Crear textura " + width + "x" + height + " formato " + format);
            return t;
        }

        public IntPtr Srv(IntPtr texture, int format)
        {
            var d = new D3D11_SHADER_RESOURCE_VIEW_DESC();
            d.Format = format; d.ViewDimension = 4; d.A = 0; d.B = 1;
            IntPtr v;
            HR.Check(Device.CreateShaderResourceView(texture, ref d, out v), "CreateShaderResourceView");
            return v;
        }

        public IntPtr Rtv(IntPtr texture, int format)
        {
            var d = new D3D11_RENDER_TARGET_VIEW_DESC();
            d.Format = format; d.ViewDimension = 4;
            IntPtr v;
            HR.Check(Device.CreateRenderTargetView(texture, ref d, out v), "CreateRenderTargetView");
            return v;
        }

        public void SetParams(float a, float b, float c, float d, float e, float f, float g, float h)
        {
            float* v = stackalloc float[8];
            v[0] = a; v[1] = b; v[2] = c; v[3] = d; v[4] = e; v[5] = f; v[6] = g; v[7] = h;
            Ctx.UpdateSubresource(constants, 0, IntPtr.Zero, (IntPtr)v, 32, 0);
        }

        /// <summary>Dibuja un rectangulo completo con el shader indicado.</summary>
        public void Draw(IntPtr rtv, float x, float y, float width, float height, IntPtr shader, params IntPtr[] inputs)
        {
            var vp = new D3D11_VIEWPORT();
            vp.X = x; vp.Y = y; vp.Width = width; vp.Height = height; vp.MaxDepth = 1;
            one[0] = rtv;
            Ctx.OMSetRenderTargets(1, one, IntPtr.Zero);
            Ctx.RSSetViewports(1, ref vp);
            Ctx.IASetInputLayout(IntPtr.Zero);
            Ctx.IASetPrimitiveTopology(4);
            Ctx.VSSetShader(vsFull, IntPtr.Zero, 0);
            Ctx.PSSetShader(shader, IntPtr.Zero, 0);
            Ctx.PSSetShaderResources(0, inputs.Length, inputs);
            one[0] = sampler;
            Ctx.PSSetSamplers(0, 1, one);
            one[0] = constants;
            Ctx.PSSetConstantBuffers(0, 1, one);
            Ctx.Draw(3, 0);
            Ctx.PSSetShaderResources(0, 4, none4);
            Ctx.OMSetRenderTargets(1, none4, IntPtr.Zero);
        }

        /// <summary>Como Draw, pero mezclando con lo que ya hay segun el alfa.</summary>
        public void DrawBlended(IntPtr rtv, float x, float y, float width, float height, IntPtr shader, params IntPtr[] inputs)
        {
            Ctx.OMSetBlendState(blend, IntPtr.Zero, -1);
            Draw(rtv, x, y, width, height, shader, inputs);
            Ctx.OMSetBlendState(IntPtr.Zero, IntPtr.Zero, -1);
        }

        public void Compute(IntPtr shader, IntPtr uav, int groupsX, int groupsY, params IntPtr[] inputs)
        {
            Ctx.CSSetShader(shader, IntPtr.Zero, 0);
            Ctx.CSSetShaderResources(0, inputs.Length, inputs);
            one[0] = uav;
            Ctx.CSSetUnorderedAccessViews(0, 1, one, IntPtr.Zero);
            one[0] = constants;
            Ctx.CSSetConstantBuffers(0, 1, one);
            Ctx.Dispatch(groupsX, groupsY, 1);
            Ctx.CSSetShaderResources(0, 4, none4);
            Ctx.CSSetUnorderedAccessViews(0, 1, none4, IntPtr.Zero);
        }

        public void CopyRegion(IntPtr dst, int dx, int dy, IntPtr src, int srcSub, int x, int y, int width, int height)
        {
            var b = new D3D11_BOX();
            b.Left = x; b.Top = y; b.Right = x + width; b.Bottom = y + height; b.Back = 1;
            Ctx.CopySubresourceRegion(dst, 0, dx, dy, 0, src, srcSub, (IntPtr)(&b));
        }

        public void Upload(IntPtr dst, int x, int y, int width, int height, IntPtr data, int pitch)
        {
            var b = new D3D11_BOX();
            b.Left = x; b.Top = y; b.Right = x + width; b.Bottom = y + height; b.Back = 1;
            Ctx.UpdateSubresource(dst, 0, (IntPtr)(&b), data, pitch, 0);
        }

        public bool Alive { get { return Device != null && Device.GetDeviceRemovedReason() >= 0; } }

        /// <summary>Lanza una excepcion si la tarjeta grafica se ha reiniciado o desconectado.</summary>
        public void CheckAlive()
        {
            int hr = Device.GetDeviceRemovedReason();
            if (hr < 0) throw new NativeException("La tarjeta gráfica se ha reiniciado", hr);
        }

        public static void Release(ref IntPtr p)
        {
            IntPtr q = p; p = IntPtr.Zero;
            if (q != IntPtr.Zero) Marshal.Release(q);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (Ctx != null) { Ctx.ClearState(); Ctx.Flush(); }
            Release(ref vsFull); Release(ref sampler); Release(ref constants);
            Release(ref PsRotate); Release(ref PsLuma); Release(ref PsChroma); Release(ref PsVideo);
            Release(ref PsCopy); Release(ref PsScale); Release(ref PsSprite); Release(ref CsDiff); Release(ref blend);
            Release(ref ManagerPtr);
            if (manager != null) { Marshal.ReleaseComObject(manager); manager = null; }
            if (Ctx != null) { Marshal.ReleaseComObject(Ctx); Ctx = null; }
            if (Device != null) { Marshal.ReleaseComObject(Device); Device = null; }
            Release(ref contextPtr); Release(ref DevicePtr);
        }
    }
}
