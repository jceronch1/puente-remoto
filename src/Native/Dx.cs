// Interoperabilidad con DXGI, Direct3D 11 y el compilador de shaders.
// Los objetos opacos (texturas, vistas, shaders...) se manejan como IntPtr y se liberan de forma
// explicita: asi no dependen del recolector de basura ni del apartamento COM del hilo.
using System;
using System.Runtime.InteropServices;
using System.Security;

namespace Puente.Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    // ---------------------------------------------------------------- DXGI

    public static class DxgiFormat
    {
        public const int R16G16B16A16_FLOAT = 10;
        public const int R8G8B8A8_UNORM = 28;
        public const int R32_UINT = 42;
        public const int R8G8_UNORM = 49;
        public const int R8_UNORM = 61;
        public const int B8G8R8A8_UNORM = 87;
        public const int NV12 = 103;
    }

    public static class HR
    {
        public const int S_OK = 0;
        public const int E_INVALIDARG = unchecked((int)0x80070057);
        public const int E_ACCESSDENIED = unchecked((int)0x80070005);
        public const int E_UNEXPECTED = unchecked((int)0x8000FFFF);
        public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
        public const int DXGI_ERROR_UNSUPPORTED = unchecked((int)0x887A0004);
        public const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        public const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
        public const int DXGI_ERROR_NOT_CURRENTLY_AVAILABLE = unchecked((int)0x887A0022);
        public const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
        public const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        public const int DXGI_ERROR_SESSION_DISCONNECTED = unchecked((int)0x887A0028);

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new NativeException(what, hr);
        }
    }

    public sealed class NativeException : Exception
    {
        public readonly int Code;
        public NativeException(string what, int hr)
            : base(what + " (0x" + hr.ToString("X8") + ")") { Code = hr; HResult = hr; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public int VendorId, DeviceId, SubSysId, Revision;
        public IntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
        public int Flags; // 2 = software
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation; // 1 identidad, 2 = 90, 3 = 180, 4 = 270
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTDUPL_DESC
    {
        public int Width, Height, RefreshNum, RefreshDen, Format, ScanlineOrdering, Scaling;
        public int Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public int AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public POINT PointerPosition;
        public int PointerVisible;
        public int TotalMetadataBufferSize;
        public int PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTDUPL_POINTER_SHAPE_INFO
    {
        public int Type; // 1 monocromo, 2 color, 4 color con mascara
        public int Width, Height, Pitch;
        public POINT HotSpot;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_SWAP_CHAIN_DESC1
    {
        public int Width, Height, Format, Stereo, SampleCount, SampleQuality, BufferUsage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIFactory1
    {
        void _01(); void _02(); void _03(); void _04();
        void _05();
        [PreserveSig] int MakeWindowAssociation(IntPtr hwnd, int flags);
        void _07(); void _08(); void _09();
        [PreserveSig] int EnumAdapters1(int index, out IDXGIAdapter1 adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIFactory2
    {
        void _01(); void _02(); void _03(); void _04();
        void _05();
        [PreserveSig] int MakeWindowAssociation(IntPtr hwnd, int flags);
        void _07(); void _08(); void _09(); void _10(); void _11();
        void _12();
        [PreserveSig] int CreateSwapChainForHwnd(IntPtr device, IntPtr hwnd, ref DXGI_SWAP_CHAIN_DESC1 desc, IntPtr fullscreen, IntPtr output, out IDXGISwapChain1 chain);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIAdapter1
    {
        void _01(); void _02(); void _03();
        [PreserveSig] int GetParent(ref Guid iid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(int index, out IDXGIOutput1 output);
        void _06(); void _07();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [ComImport, Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIDevice
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] int GetAdapter(out IDXGIAdapter1Base adapter);
        void _06(); void _07();
        [PreserveSig] int SetGPUThreadPriority(int priority);
    }

    [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIAdapter1Base
    {
        void _01(); void _02(); void _03();
        [PreserveSig] int GetParent(ref Guid iid, out IntPtr parent);
    }

    [ComImport, Guid("00cddea8-939b-4b83-a340-a685226666cc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIOutput1
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC desc);
        void _06(); void _07();
        [PreserveSig] int WaitForVBlank();
        void _09(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16();
        void _17(); void _18(); void _19();
        [PreserveSig] int DuplicateOutput(IntPtr device, out IDXGIOutputDuplication dup);
    }

    [ComImport, Guid("191cfac3-a341-470d-b26e-a864f428319c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGIOutputDuplication
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] void GetDesc(out DXGI_OUTDUPL_DESC desc);
        [PreserveSig] int AcquireNextFrame(int timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource);
        [PreserveSig] int GetFrameDirtyRects(int size, IntPtr buffer, out int required);
        [PreserveSig] int GetFrameMoveRects(int size, IntPtr buffer, out int required);
        [PreserveSig] int GetFramePointerShape(int size, IntPtr buffer, out int required, out DXGI_OUTDUPL_POINTER_SHAPE_INFO info);
        void _10(); void _11();
        [PreserveSig] int ReleaseFrame();
    }

    [ComImport, Guid("790a45f7-0d42-4876-983a-0a55cfe6f4aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IDXGISwapChain1
    {
        void _01(); void _02(); void _03(); void _04();
        void _05();
        [PreserveSig] int Present(int syncInterval, int flags);
        [PreserveSig] int GetBuffer(int index, ref Guid iid, out IntPtr surface);
        void _08(); void _09(); void _10();
        [PreserveSig] int ResizeBuffers(int count, int width, int height, int format, int flags);
    }

    // ---------------------------------------------------------------- Direct3D 11

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BUFFER_DESC { public int ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE { public IntPtr Data; public int RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BOX { public int Left, Top, Front, Right, Bottom, Back; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIEWPORT { public float X, Y, Width, Height, MinDepth, MaxDepth; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SHADER_RESOURCE_VIEW_DESC { public int Format, ViewDimension, A, B, C, D; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RENDER_TARGET_VIEW_DESC { public int Format, ViewDimension, A, B, C; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_UNORDERED_ACCESS_VIEW_DESC { public int Format, ViewDimension, FirstElement, NumElements, Flags; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SAMPLER_DESC
    {
        public int Filter, AddressU, AddressV, AddressW;
        public float MipLODBias;
        public int MaxAnisotropy, ComparisonFunc;
        public float B0, B1, B2, B3, MinLOD, MaxLOD;
    }

    public static class D3D
    {
        public const int USAGE_DEFAULT = 0, USAGE_DYNAMIC = 2, USAGE_STAGING = 3;
        public const int BIND_CONSTANT_BUFFER = 4, BIND_SHADER_RESOURCE = 8, BIND_RENDER_TARGET = 0x20, BIND_UNORDERED_ACCESS = 0x80, BIND_VIDEO_ENCODER = 0x400;
        public const int CPU_WRITE = 0x10000, CPU_READ = 0x20000;
        public const int MISC_BUFFER_ALLOW_RAW_VIEWS = 0x20;
        public const int MAP_READ = 1, MAP_WRITE_DISCARD = 4;

        [DllImport("d3d11.dll", ExactSpelling = true)]
        public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags,
            [MarshalAs(UnmanagedType.LPArray)] int[] levels, int levelCount, int sdk,
            out IntPtr device, out int level, out IntPtr context);

        [DllImport("dxgi.dll", ExactSpelling = true)]
        public static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);

        [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
        public static extern int D3DCompile(byte[] src, IntPtr size, [MarshalAs(UnmanagedType.LPStr)] string name, IntPtr defines, IntPtr include,
            [MarshalAs(UnmanagedType.LPStr)] string entry, [MarshalAs(UnmanagedType.LPStr)] string target, int flags1, int flags2,
            out ID3DBlob code, out ID3DBlob errors);
    }

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ID3DBlob
    {
        [PreserveSig] IntPtr GetBufferPointer();
        [PreserveSig] IntPtr GetBufferSize();
    }

    [ComImport, Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface ID3D10Multithread
    {
        [PreserveSig] void Enter();
        [PreserveSig] void Leave();
        [PreserveSig] int SetMultithreadProtected(int value);
        [PreserveSig] int GetMultithreadProtected();
    }

    [ComImport, Guid("db6f6ddb-ac77-4e88-8253-819df9bbf140"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface ID3D11Device
    {
        [PreserveSig] int CreateBuffer(ref D3D11_BUFFER_DESC desc, IntPtr init, out IntPtr buffer);
        void _02();
        [PreserveSig] int CreateTexture2D(ref D3D11_TEXTURE2D_DESC desc, IntPtr init, out IntPtr texture);
        void _04();
        [PreserveSig] int CreateShaderResourceView(IntPtr resource, ref D3D11_SHADER_RESOURCE_VIEW_DESC desc, out IntPtr view);
        [PreserveSig] int CreateUnorderedAccessView(IntPtr resource, ref D3D11_UNORDERED_ACCESS_VIEW_DESC desc, out IntPtr view);
        [PreserveSig] int CreateRenderTargetView(IntPtr resource, ref D3D11_RENDER_TARGET_VIEW_DESC desc, out IntPtr view);
        void _08(); void _09();
        [PreserveSig] int CreateVertexShader(IntPtr code, IntPtr size, IntPtr linkage, out IntPtr shader);
        void _11(); void _12();
        [PreserveSig] int CreatePixelShader(IntPtr code, IntPtr size, IntPtr linkage, out IntPtr shader);
        void _14(); void _15();
        [PreserveSig] int CreateComputeShader(IntPtr code, IntPtr size, IntPtr linkage, out IntPtr shader);
        void _17();
        [PreserveSig] int CreateBlendState(IntPtr desc, out IntPtr state);
        void _19(); void _20();
        [PreserveSig] int CreateSamplerState(ref D3D11_SAMPLER_DESC desc, out IntPtr sampler);
        void _22(); void _23(); void _24(); void _25(); void _26();
        [PreserveSig] int CheckFormatSupport(int format, out int support);
        void _28(); void _29(); void _30(); void _31(); void _32(); void _33(); void _34();
        [PreserveSig] int GetFeatureLevel();
        [PreserveSig] int GetCreationFlags();
        [PreserveSig] int GetDeviceRemovedReason();
    }

    [ComImport, Guid("c0bfa96c-e089-44fb-8eaf-26f8796190da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface ID3D11DeviceContext
    {
        void _c1(); void _c2(); void _c3(); void _c4();                                  // ID3D11DeviceChild
        void _001();
        [PreserveSig] void PSSetShaderResources(int start, int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] views);
        [PreserveSig] void PSSetShader(IntPtr shader, IntPtr instances, int count);
        [PreserveSig] void PSSetSamplers(int start, int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] samplers);
        [PreserveSig] void VSSetShader(IntPtr shader, IntPtr instances, int count);
        void _006();
        [PreserveSig] void Draw(int count, int start);
        [PreserveSig] int Map(IntPtr resource, int sub, int type, int flags, out D3D11_MAPPED_SUBRESOURCE mapped);
        [PreserveSig] void Unmap(IntPtr resource, int sub);
        [PreserveSig] void PSSetConstantBuffers(int start, int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] buffers);
        [PreserveSig] void IASetInputLayout(IntPtr layout);
        void _012(); void _013(); void _014(); void _015(); void _016(); void _017();
        [PreserveSig] void IASetPrimitiveTopology(int topology);
        void _019(); void _020(); void _021(); void _022(); void _023(); void _024(); void _025(); void _026();
        [PreserveSig] void OMSetRenderTargets(int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] views, IntPtr depth);
        void _028();
        [PreserveSig] void OMSetBlendState(IntPtr state, IntPtr factor, int mask);
        void _030(); void _031(); void _032(); void _033(); void _034();
        [PreserveSig] void Dispatch(int x, int y, int z);
        void _036(); void _037();
        [PreserveSig] void RSSetViewports(int count, ref D3D11_VIEWPORT viewport);
        void _039();
        [PreserveSig] void CopySubresourceRegion(IntPtr dst, int dstSub, int x, int y, int z, IntPtr src, int srcSub, IntPtr box);
        [PreserveSig] void CopyResource(IntPtr dst, IntPtr src);
        [PreserveSig] void UpdateSubresource(IntPtr dst, int sub, IntPtr box, IntPtr data, int rowPitch, int depthPitch);
        void _043();
        [PreserveSig] void ClearRenderTargetView(IntPtr view, [MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] float[] color);
        [PreserveSig] void ClearUnorderedAccessViewUint(IntPtr view, [MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] int[] values);
        void _046(); void _047(); void _048(); void _049(); void _050(); void _051(); void _052(); void _053(); void _054();
        void _055(); void _056(); void _057(); void _058(); void _059(); void _060();
        [PreserveSig] void CSSetShaderResources(int start, int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] views);
        [PreserveSig] void CSSetUnorderedAccessViews(int start, int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] views, IntPtr initial);
        [PreserveSig] void CSSetShader(IntPtr shader, IntPtr instances, int count);
        void _064();
        [PreserveSig] void CSSetConstantBuffers(int start, int count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] buffers);
        void _066(); void _067(); void _068(); void _069(); void _070(); void _071(); void _072(); void _073(); void _074(); void _075();
        void _076(); void _077(); void _078(); void _079(); void _080(); void _081(); void _082(); void _083(); void _084(); void _085();
        void _086(); void _087(); void _088(); void _089(); void _090(); void _091(); void _092(); void _093(); void _094(); void _095();
        void _096(); void _097(); void _098(); void _099(); void _100(); void _101(); void _102(); void _103();
        [PreserveSig] void ClearState();
        [PreserveSig] void Flush();
    }
}
