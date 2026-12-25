// Interoperabilidad con Media Foundation (codificadores y decodificadores de video y audio).
using System;
using System.Runtime.InteropServices;
using System.Security;

namespace Puente.Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_REGISTER_TYPE_INFO { public Guid Major, Sub; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_STREAM_INFO { public int Flags, Size, Alignment; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_DATA_BUFFER
    {
        public int StreamId;
        public IntPtr Sample;
        public int Status;
        public IntPtr Events;
    }

    /// <summary>VARIANT minimo: solo enteros sin signo y booleanos, lo unico que pide ICodecAPI.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct SimpleVariant
    {
        [FieldOffset(0)] public short Vt;
        [FieldOffset(8)] public int I4;
        [FieldOffset(8)] public long I8;
        public static SimpleVariant UInt(int v) { var r = new SimpleVariant(); r.Vt = 19; r.I4 = v; return r; }
        public static SimpleVariant Bool(bool v) { var r = new SimpleVariant(); r.Vt = 11; r.I4 = v ? 0xFFFF : 0; return r; }
        public static SimpleVariant ULong(long v) { var r = new SimpleVariant(); r.Vt = 21; r.I8 = v; return r; }
    }

    public static class MF
    {
        public const int VERSION = 0x00020070;
        public const int E_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        public const int E_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        public const int E_NOTACCEPTING = unchecked((int)0xC00D36B5);
        public const int E_SHUTDOWN = unchecked((int)0xC00D3E85);
        public const int E_NO_EVENTS = unchecked((int)0xC00D3E80);
        public const int EVENT_NO_WAIT = 1;
        public const int E_NO_MORE_TYPES = unchecked((int)0xC00D36B9);

        public const int MSG_FLUSH = 0, MSG_DRAIN = 1, MSG_SET_D3D_MANAGER = 2;
        public const int MSG_BEGIN_STREAMING = 0x10000000, MSG_END_STREAMING = 0x10000001, MSG_START_OF_STREAM = 0x10000003;
        public const int EV_NEED_INPUT = 601, EV_HAVE_OUTPUT = 602;

        public const int ENUM_SYNC = 1, ENUM_ASYNC = 2, ENUM_HARDWARE = 4, ENUM_SORT = 0x40;
        public const int OUT_PROVIDES_SAMPLES = 0x100, OUT_CAN_PROVIDE_SAMPLES = 0x200;

        public static readonly Guid MediaVideo = FourCC("vids");
        public static readonly Guid MediaAudio = FourCC("auds");
        public static readonly Guid H264 = FourCC("H264");
        public static readonly Guid HEVC = FourCC("HEVC");
        public static readonly Guid NV12 = FourCC("NV12");
        public static readonly Guid AAC = new Guid("00001610-0000-0010-8000-00AA00389B71");
        public static readonly Guid PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");

        public static readonly Guid CatVideoEncoder = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a");
        public static readonly Guid CatVideoDecoder = new Guid("d6c02d4b-6833-45b4-971a-05a4b04bab91");
        public static readonly Guid CatAudioEncoder = new Guid("91c64bd0-f91e-4d8c-9276-db248279d975");
        public static readonly Guid CatAudioDecoder = new Guid("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");

        public static readonly Guid MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MT_AVG_BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        public static readonly Guid MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static readonly Guid MT_PIXEL_ASPECT = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        public static readonly Guid MT_INTERLACE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid MT_PROFILE = new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036");
        public static readonly Guid MT_NOMINAL_RANGE = new Guid("c21b8ee5-b956-4071-8daf-325edf5cab11");
        public static readonly Guid MT_YUV_MATRIX = new Guid("3e23d450-2c75-4d25-a00e-b91670d12327");
        public static readonly Guid MT_PRIMARIES = new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
        public static readonly Guid MT_TRANSFER = new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93");
        public static readonly Guid MT_DEFAULT_STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        public static readonly Guid MT_USER_DATA = new Guid("b6bc765f-4c3b-40a4-bd51-2535b66fe09d");
        public static readonly Guid MT_AUDIO_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        public static readonly Guid MT_AUDIO_RATE = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        public static readonly Guid MT_AUDIO_BITS = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        public static readonly Guid MT_AUDIO_BLOCK_ALIGN = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
        public static readonly Guid MT_AUDIO_AVG_BYTES = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        public static readonly Guid MT_AAC_PAYLOAD = new Guid("bfbabe79-7434-4d1c-94f0-72a3b9e17188");

        public static readonly Guid TRANSFORM_ASYNC = new Guid("f81a699a-649a-497d-8c73-29f8fed6ad7a");
        public static readonly Guid TRANSFORM_ASYNC_UNLOCK = new Guid("e5666d6b-3422-4eb6-a421-da7db1f8e207");
        public static readonly Guid SA_D3D11_AWARE = new Guid("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
        public static readonly Guid SA_D3D11_BINDFLAGS = new Guid("eacf97ad-065c-4408-bee3-fdcbfd128be2");
        public static readonly Guid FRIENDLY_NAME = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
        public static readonly Guid HARDWARE_URL = new Guid("2fb866ac-b078-4942-ab6c-003d05cda674");
        public static readonly Guid VENDOR_ID = new Guid("3aecb0cc-035b-4bcc-8185-2b8d551ef3af");
        public static readonly Guid ENUM_ADAPTER_LUID = new Guid("1d39518c-e220-4da8-a07f-ba172552d6b1");
        public static readonly Guid SAMPLE_CLEAN_POINT = new Guid("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

        public static readonly Guid API_RATE_CONTROL = new Guid("1c0608e9-370c-4710-8a58-cb6181c42423");
        public static readonly Guid API_QUALITY = new Guid("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
        public static readonly Guid API_MEAN_BITRATE = new Guid("f7222374-2144-4815-b550-a37f8e12ee52");
        public static readonly Guid API_MAX_BITRATE = new Guid("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
        public static readonly Guid API_BUFFER_SIZE = new Guid("0db96574-b6a4-4c8b-8106-3773de0310cd");
        public static readonly Guid API_QUALITY_VS_SPEED = new Guid("98332df8-03cd-476b-89fa-3f9e442dec9f");
        public static readonly Guid API_B_COUNT = new Guid("8d390aac-dc5c-4200-b57f-814d04babab2");
        public static readonly Guid API_GOP_SIZE = new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        public static readonly Guid API_FORCE_KEY = new Guid("398c1b98-8353-475a-9ef2-8f265d260345");
        public static readonly Guid API_LOW_LATENCY = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid API_MIN_QP = new Guid("0ee22c6a-a37c-4568-b5f1-9d4c2b3ab886");
        public static readonly Guid API_MAX_QP = new Guid("3daf6f66-a6a7-45e0-a8e5-f2743f46a3a2");
        public static readonly Guid API_CABAC = new Guid("ee6cad62-d305-4248-a50e-e1b255f7caf8");

        public static Guid FourCC(string s)
        {
            int v = s[0] | (s[1] << 8) | (s[2] << 16) | (s[3] << 24);
            return new Guid(v, 0, 0x10, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71);
        }

        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFShutdown();
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateSample(out IMFSample sample);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateMemoryBuffer(int size, out IMFMediaBuffer buffer);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateAttributes(out IMFAttributes attrs, int size);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateDXGIDeviceManager(out int token, out IMFDXGIDeviceManager manager);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateDXGISurfaceBuffer(ref Guid iid, IntPtr surface, int sub, int bottomUp, out IMFMediaBuffer buffer);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFTEnumEx(Guid category, int flags, IntPtr inputType, IntPtr outputType, out IntPtr activates, out int count);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFTEnum2(Guid category, int flags, IntPtr inputType, IntPtr outputType, IMFAttributes attrs, out IntPtr activates, out int count);

        static readonly object gate = new object();
        static bool started;

        /// <summary>Arranca Media Foundation una sola vez por proceso.</summary>
        public static void Startup()
        {
            lock (gate)
            {
                if (started) return;
                HR.Check(MFStartup(VERSION, 1), "Media Foundation no está disponible en este Windows");
                started = true;
            }
        }
    }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFAttributes
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] int GetUINT32(ref Guid key, out int value);
        [PreserveSig] int GetUINT64(ref Guid key, out long value);
        void _07();
        [PreserveSig] int GetGUID(ref Guid key, out Guid value);
        void _09();
        [PreserveSig] int GetString(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] char[] value, int size, out int length);
        void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18();
        [PreserveSig] int SetUINT32(ref Guid key, int value);
        [PreserveSig] int SetUINT64(ref Guid key, long value);
        void _21();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        void _23();
        [PreserveSig] int SetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] value, int size);
        void _25(); void _26(); void _27(); void _28(); void _29(); void _30();
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFMediaType
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] int GetUINT32(ref Guid key, out int value);
        [PreserveSig] int GetUINT64(ref Guid key, out long value);
        void _07();
        [PreserveSig] int GetGUID(ref Guid key, out Guid value);
        void _09(); void _10(); void _11();
        [PreserveSig] int GetBlobSize(ref Guid key, out int size);
        [PreserveSig] int GetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] value, int size, out int length);
        void _14(); void _15(); void _16(); void _17(); void _18();
        [PreserveSig] int SetUINT32(ref Guid key, int value);
        [PreserveSig] int SetUINT64(ref Guid key, long value);
        void _21();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        void _23();
        [PreserveSig] int SetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] value, int size);
        void _25(); void _26(); void _27(); void _28(); void _29(); void _30();
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFSample
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] int GetUINT32(ref Guid key, out int value);
        void _06(); void _07(); void _08(); void _09(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15();
        void _16(); void _17(); void _18(); void _19(); void _20(); void _21(); void _22(); void _23(); void _24(); void _25();
        void _26(); void _27(); void _28(); void _29(); void _30();
        void _31(); void _32();
        [PreserveSig] int GetSampleTime(out long time);
        [PreserveSig] int SetSampleTime(long time);
        void _35();
        [PreserveSig] int SetSampleDuration(long duration);
        [PreserveSig] int GetBufferCount(out int count);
        [PreserveSig] int GetBufferByIndex(int index, out IMFMediaBuffer buffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr data, out int max, out int current);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int length);
        [PreserveSig] int SetCurrentLength(int length);
        [PreserveSig] int GetMaxLength(out int length);
    }

    [ComImport, Guid("e7174cfa-1c9e-48b1-8866-626226bfc258"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFDXGIBuffer
    {
        [PreserveSig] int GetResource(ref Guid iid, out IntPtr resource);
        [PreserveSig] int GetSubresourceIndex(out int index);
    }

    [ComImport, Guid("eb533d5d-2db6-40f8-97a9-494692014f07"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFDXGIDeviceManager
    {
        void _01(); void _02(); void _03(); void _04();
        [PreserveSig] int ResetDevice(IntPtr device, int token);
    }

    [ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFTransform
    {
        void _01(); void _02();
        [PreserveSig] int GetStreamIDs(int inCount, [MarshalAs(UnmanagedType.LPArray)] int[] ins, int outCount, [MarshalAs(UnmanagedType.LPArray)] int[] outs);
        void _04();
        [PreserveSig] int GetOutputStreamInfo(int id, out MFT_OUTPUT_STREAM_INFO info);
        [PreserveSig] int GetAttributes(out IMFAttributes attrs);
        void _07();
        [PreserveSig] int GetOutputStreamAttributes(int id, out IMFAttributes attrs);
        void _09(); void _10();
        [PreserveSig] int GetInputAvailableType(int id, int index, out IMFMediaType type);
        [PreserveSig] int GetOutputAvailableType(int id, int index, out IMFMediaType type);
        [PreserveSig] int SetInputType(int id, IMFMediaType type, int flags);
        [PreserveSig] int SetOutputType(int id, IMFMediaType type, int flags);
        void _15();
        [PreserveSig] int GetOutputCurrentType(int id, out IMFMediaType type);
        void _17(); void _18(); void _19(); void _20();
        [PreserveSig] int ProcessMessage(int message, IntPtr param);
        [PreserveSig] int ProcessInput(int id, IMFSample sample, int flags);
        [PreserveSig] int ProcessOutput(int flags, int count, ref MFT_OUTPUT_DATA_BUFFER buffer, out int status);
    }

    [ComImport, Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFMediaEventGenerator
    {
        [PreserveSig] int GetEvent(int flags, out IMFMediaEvent ev);
    }

    [ComImport, Guid("DF598932-F10C-4E39-BBA2-C308F101DAA3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFMediaEvent
    {
        void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09(); void _10();
        void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18(); void _19(); void _20();
        void _21(); void _22(); void _23(); void _24(); void _25(); void _26(); void _27(); void _28(); void _29(); void _30();
        [PreserveSig] int GetEventType(out int type);
        void _32();
        [PreserveSig] int GetStatus(out int status);
    }

    [ComImport, Guid("7FEE9E9A-4A89-47a6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface IMFActivate
    {
        void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09();
        [PreserveSig] int GetString(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] char[] value, int size, out int length);
        void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18(); void _19(); void _20();
        void _21(); void _22(); void _23(); void _24(); void _25(); void _26(); void _27(); void _28(); void _29(); void _30();
        [PreserveSig] int ActivateObject(ref Guid iid, out IMFTransform transform);
        [PreserveSig] int ShutdownObject();
    }

    [ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    public interface ICodecAPI
    {
        [PreserveSig] int IsSupported(ref Guid api);
        [PreserveSig] int IsModifiable(ref Guid api);
        void _03(); void _04(); void _05();
        [PreserveSig] int GetValue(ref Guid api, out SimpleVariant value);
        [PreserveSig] int SetValue(ref Guid api, ref SimpleVariant value);
    }
}
