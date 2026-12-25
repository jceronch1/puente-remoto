// Decodificacion de video con Media Foundation: por GPU (DXVA) y, si no se puede, por software.
using System;
using System.Runtime.InteropServices;
using Puente.Native;

namespace Puente.Video
{
    /// <summary>Un fotograma decodificado: una textura de la GPU o planos NV12 en memoria. Solo es valido durante la llamada.</summary>
    public unsafe struct DecodedFrame
    {
        public IntPtr Texture;
        public int Subresource;
        public byte* Y;
        public byte* Uv;
        public int Pitch;
    }

    public delegate void DecodedHandler(ref DecodedFrame frame);

    public sealed unsafe class MfDecoder : IDisposable
    {
        static Guid iidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        static Guid iidTransform = typeof(IMFTransform).GUID;

        readonly Gpu gpu;
        readonly Codec codec;
        readonly int width, height;
        readonly DecodedHandler output;
        IMFTransform mft;
        IMFActivate activate;
        bool providesSamples;
        int outSize, codedHeight, stride;

        public bool Hardware { get; private set; }

        MfDecoder(Gpu gpu, Codec codec, int width, int height, DecodedHandler output)
        {
            this.gpu = gpu; this.codec = codec; this.width = width; this.height = height; this.output = output;
        }

        public static MfDecoder Create(Gpu gpu, Codec codec, int width, int height, bool allowHardware, DecodedHandler output)
        {
            MF.Startup();
            Exception last = null;
            for (int pass = allowHardware && !gpu.Software && gpu.ManagerPtr != IntPtr.Zero ? 0 : 1; pass < 2; pass++)
            {
                var d = new MfDecoder(gpu, codec, width, height, output);
                try { d.Init(pass == 0); Log.Info("Decodificador " + codec + (pass == 0 ? " por GPU" : " por software")); return d; }
                catch (Exception e) { last = e; Log.Warn("Decodificador " + (pass == 0 ? "por GPU" : "por software") + " no disponible: " + e.Message); d.Dispose(); }
            }
            throw new InvalidOperationException("Este equipo no puede decodificar el vídeo (" + codec + ")", last);
        }

        /// <summary>Indica si este Windows tiene decodificador para el formato.</summary>
        public static bool Supports(Codec codec)
        {
            MF.Startup();
            IMFActivate a = Find(codec);
            if (a == null) return false;
            Marshal.ReleaseComObject(a);
            return true;
        }

        static IMFActivate Find(Codec codec)
        {
            var type = new MFT_REGISTER_TYPE_INFO();
            type.Major = MF.MediaVideo;
            type.Sub = codec == Codec.Hevc ? MF.HEVC : MF.H264;
            IntPtr list; int count;
            if (MF.MFTEnumEx(MF.CatVideoDecoder, MF.ENUM_SYNC | MF.ENUM_SORT, (IntPtr)(&type), IntPtr.Zero, out list, out count) < 0 || list == IntPtr.Zero) return null;
            IMFActivate first = null;
            for (int i = 0; i < count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                if (first == null) first = (IMFActivate)Marshal.GetObjectForIUnknown(p);
                Marshal.Release(p);
            }
            Marshal.FreeCoTaskMem(list);
            return first;
        }

        void Init(bool hardware)
        {
            activate = Find(codec);
            if (activate == null) throw new NotSupportedException("falta el códec " + codec);
            HR.Check(activate.ActivateObject(ref iidTransform, out mft), "Activar decodificador");
            IMFAttributes attrs;
            if (mft.GetAttributes(out attrs) >= 0 && attrs != null)
            {
                Guid k = MF.API_LOW_LATENCY;
                attrs.SetUINT32(ref k, 1);
                Marshal.ReleaseComObject(attrs);
            }
            if (hardware) HR.Check(mft.ProcessMessage(MF.MSG_SET_D3D_MANAGER, gpu.ManagerPtr), "Sin decodificación por GPU");
            Hardware = hardware;

            IMFMediaType t;
            HR.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            try
            {
                Guid k = MF.MT_MAJOR_TYPE, v = MF.MediaVideo;
                t.SetGUID(ref k, ref v);
                k = MF.MT_SUBTYPE; v = codec == Codec.Hevc ? MF.HEVC : MF.H264;
                t.SetGUID(ref k, ref v);
                k = MF.MT_FRAME_SIZE; t.SetUINT64(ref k, ((long)width << 32) | (uint)height);
                k = MF.MT_INTERLACE; t.SetUINT32(ref k, 2);
                HR.Check(mft.SetInputType(0, t, 0), "Entrada del decodificador");
            }
            finally { Marshal.ReleaseComObject(t); }
            ChooseOutput();
            mft.ProcessMessage(MF.MSG_BEGIN_STREAMING, IntPtr.Zero);
            mft.ProcessMessage(MF.MSG_START_OF_STREAM, IntPtr.Zero);
        }

        void ChooseOutput()
        {
            for (int i = 0; ; i++)
            {
                IMFMediaType t;
                HR.Check(mft.GetOutputAvailableType(0, i, out t), "El decodificador no ofrece NV12");
                try
                {
                    Guid k = MF.MT_SUBTYPE, sub;
                    if (t.GetGUID(ref k, out sub) < 0 || sub != MF.NV12) continue;
                    HR.Check(mft.SetOutputType(0, t, 0), "Salida del decodificador");
                    long size;
                    k = MF.MT_FRAME_SIZE;
                    codedHeight = t.GetUINT64(ref k, out size) >= 0 ? (int)(size & 0xFFFFFFFF) : height;
                    int w = (int)(size >> 32);
                    k = MF.MT_DEFAULT_STRIDE;
                    if (t.GetUINT32(ref k, out stride) < 0 || stride <= 0) stride = w;
                    MFT_OUTPUT_STREAM_INFO info;
                    HR.Check(mft.GetOutputStreamInfo(0, out info), "GetOutputStreamInfo");
                    providesSamples = (info.Flags & (MF.OUT_PROVIDES_SAMPLES | MF.OUT_CAN_PROVIDE_SAMPLES)) != 0;
                    outSize = Math.Max(info.Size, stride * codedHeight * 3 / 2);
                    return;
                }
                finally { Marshal.ReleaseComObject(t); }
            }
        }

        /// <summary>Decodifica un fotograma y entrega los que salgan (normalmente uno). Devuelve cuantos.</summary>
        public int Decode(byte[] data, int offset, int length, long time)
        {
            IMFMediaBuffer buffer;
            IMFSample sample;
            HR.Check(MF.MFCreateMemoryBuffer(length, out buffer), "MFCreateMemoryBuffer");
            HR.Check(MF.MFCreateSample(out sample), "MFCreateSample");
            int frames = 0;
            try
            {
                IntPtr p; int max, cur;
                HR.Check(buffer.Lock(out p, out max, out cur), "Lock");
                Marshal.Copy(data, offset, p, length);
                buffer.Unlock();
                buffer.SetCurrentLength(length);
                sample.AddBuffer(buffer);
                sample.SetSampleTime(time);
                int hr = mft.ProcessInput(0, sample, 0);
                if (hr == MF.E_NOTACCEPTING)
                {
                    while (ReadOutput()) frames++;
                    hr = mft.ProcessInput(0, sample, 0);
                }
                HR.Check(hr, "ProcessInput del decodificador");
                while (ReadOutput()) frames++;
            }
            finally { Marshal.ReleaseComObject(sample); Marshal.ReleaseComObject(buffer); }
            return frames;
        }

        bool ReadOutput()
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IMFSample own = null;
                IntPtr ownPtr = IntPtr.Zero;
                if (!providesSamples)
                {
                    IMFMediaBuffer b;
                    HR.Check(MF.MFCreateSample(out own), "MFCreateSample");
                    HR.Check(MF.MFCreateMemoryBuffer(outSize, out b), "MFCreateMemoryBuffer");
                    own.AddBuffer(b);
                    Marshal.ReleaseComObject(b);
                    ownPtr = Marshal.GetComInterfaceForObject(own, typeof(IMFSample));
                }
                var d = new MFT_OUTPUT_DATA_BUFFER();
                d.Sample = ownPtr;
                int status;
                int hr = mft.ProcessOutput(0, 1, ref d, out status);
                if (d.Events != IntPtr.Zero) Marshal.Release(d.Events);
                try
                {
                    if (hr == MF.E_NEED_MORE_INPUT) return false;
                    if (hr == MF.E_STREAM_CHANGE) { ChooseOutput(); continue; }
                    HR.Check(hr, "ProcessOutput del decodificador");
                    if (d.Sample == IntPtr.Zero) return false;
                    var s = (IMFSample)Marshal.GetUniqueObjectForIUnknown(d.Sample);
                    try { Deliver(s); } finally { Marshal.ReleaseComObject(s); }
                    return true;
                }
                finally
                {
                    if (d.Sample != IntPtr.Zero) Marshal.Release(d.Sample);
                    if (own != null) Marshal.ReleaseComObject(own);
                }
            }
            return false;
        }

        void Deliver(IMFSample sample)
        {
            IMFMediaBuffer buffer;
            HR.Check(sample.GetBufferByIndex(0, out buffer), "GetBufferByIndex");
            try
            {
                var f = new DecodedFrame();
                var dx = buffer as IMFDXGIBuffer;
                if (dx != null)
                {
                    HR.Check(dx.GetResource(ref iidTexture, out f.Texture), "Textura decodificada");
                    try { dx.GetSubresourceIndex(out f.Subresource); output(ref f); }
                    finally { Marshal.Release(f.Texture); }
                    return;
                }
                IntPtr p; int max, cur;
                HR.Check(buffer.Lock(out p, out max, out cur), "Lock");
                try
                {
                    f.Y = (byte*)p; f.Uv = f.Y + stride * codedHeight; f.Pitch = stride;
                    output(ref f);
                }
                finally { buffer.Unlock(); }
            }
            finally { Marshal.ReleaseComObject(buffer); }
        }

        public void Dispose()
        {
            if (mft != null) { mft.ProcessMessage(MF.MSG_END_STREAMING, IntPtr.Zero); }
            if (activate != null) { activate.ShutdownObject(); Marshal.ReleaseComObject(activate); activate = null; }
            if (mft != null) { Marshal.FinalReleaseComObject(mft); mft = null; }
        }
    }
}
