// Interoperabilidad con WASAPI: captura de lo que suena en el equipo y reproduccion en el visor.
using System;
using System.Runtime.InteropServices;
using System.Security;

namespace Puente.Audio
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WAVEFORMATEX
    {
        public short Tag, Channels;
        public int Rate, BytesPerSecond;
        public short BlockAlign, Bits, Extra;

        /// <summary>Formato interno de Puente: 48 kHz, estereo, 16 bits.</summary>
        public static WAVEFORMATEX Internal()
        {
            var f = new WAVEFORMATEX();
            f.Tag = 1; f.Channels = 2; f.Rate = 48000; f.Bits = 16; f.BlockAlign = 4; f.BytesPerSecond = 192000;
            return f;
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void _01();
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr param, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void _02();
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long bufferDuration, long periodicity, ref WAVEFORMATEX format, IntPtr session);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int frames);
        void _05(); void _06(); void _07();
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long position, out long time);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), SuppressUnmanagedCodeSecurity]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(int frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(int frames, int flags);
    }

    /// <summary>Un flujo WASAPI abierto sobre el dispositivo de salida predeterminado.</summary>
    sealed class AudioStream : IDisposable
    {
        // Conversion automatica al formato del dispositivo, con buena calidad.
        const int Convert = unchecked((int)0x80000000) | 0x08000000, Loopback = 0x00020000;
        public IAudioClient Client;
        public object Service;
        public string DeviceId;
        public int BufferFrames;

        public static string DefaultId()
        {
            IMMDevice d = Default();
            if (d == null) return null;
            string id;
            int hr = d.GetId(out id);
            Marshal.ReleaseComObject(d);
            return hr < 0 ? null : id;
        }

        static IMMDevice Default()
        {
            var e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice d;
            int hr = e.GetDefaultAudioEndpoint(0 /* salida */, 0, out d);
            Marshal.ReleaseComObject(e);
            return hr < 0 ? null : d;
        }

        /// <summary>Abre el dispositivo; devuelve null si el equipo no tiene salida de audio.</summary>
        public static AudioStream Open(bool capture, int bufferMs)
        {
            IMMDevice d = Default();
            if (d == null) return null;
            var s = new AudioStream();
            try
            {
                d.GetId(out s.DeviceId);
                Guid iid = typeof(IAudioClient).GUID;
                object o;
                if (d.Activate(ref iid, 23, IntPtr.Zero, out o) < 0) return null;
                s.Client = (IAudioClient)o;
                WAVEFORMATEX f = WAVEFORMATEX.Internal();
                int hr = s.Client.Initialize(0, Convert | (capture ? Loopback : 0), bufferMs * 10000L, 0, ref f, IntPtr.Zero);
                Native.HR.Check(hr, "Abrir audio");
                Native.HR.Check(s.Client.GetBufferSize(out s.BufferFrames), "Búfer de audio");
                iid = capture ? typeof(IAudioCaptureClient).GUID : typeof(IAudioRenderClient).GUID;
                Native.HR.Check(s.Client.GetService(ref iid, out s.Service), "Servicio de audio");
                return s;
            }
            catch { s.Dispose(); throw; }
            finally { Marshal.ReleaseComObject(d); }
        }

        public void Dispose()
        {
            if (Client != null) Client.Stop();
            if (Service != null) { Marshal.ReleaseComObject(Service); Service = null; }
            if (Client != null) { Marshal.ReleaseComObject(Client); Client = null; }
        }
    }
}
