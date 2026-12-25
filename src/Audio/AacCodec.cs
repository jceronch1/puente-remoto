// AAC con los codecs incluidos en Windows. Entrada y salida: 48 kHz, estereo, 16 bits.
using System;
using System.Runtime.InteropServices;
using Puente.Native;

namespace Puente.Audio
{
    /// <summary>Codificador o decodificador AAC sincrono.</summary>
    public sealed class AacCodec : IDisposable
    {
        const int BytesPerSecond = 20000; // 160 kb/s
        IMFTransform mft;
        IMFActivate activate;
        int outSize;
        bool providesSamples;
        long time;

        public static AacCodec CreateEncoder() { return Create(true); }
        public static AacCodec CreateDecoder() { return Create(false); }

        static AacCodec Create(bool encoder)
        {
            MF.Startup();
            var c = new AacCodec();
            try { return c.Init(encoder) ? c : null; }
            catch (NativeException e) { Log.Warn("AAC no disponible: " + e.Message); c.Dispose(); return null; }
        }

        unsafe bool Init(bool encoder)
        {
            var type = new MFT_REGISTER_TYPE_INFO();
            type.Major = MF.MediaAudio; type.Sub = MF.AAC;
            IntPtr list; int count;
            int hr = encoder
                ? MF.MFTEnumEx(MF.CatAudioEncoder, MF.ENUM_SYNC | MF.ENUM_SORT, IntPtr.Zero, (IntPtr)(&type), out list, out count)
                : MF.MFTEnumEx(MF.CatAudioDecoder, MF.ENUM_SYNC | MF.ENUM_SORT, (IntPtr)(&type), IntPtr.Zero, out list, out count);
            if (hr < 0 || count == 0) return false;
            for (int i = 0; i < count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                if (activate == null) activate = (IMFActivate)Marshal.GetObjectForIUnknown(p);
                Marshal.Release(p);
            }
            Marshal.FreeCoTaskMem(list);
            Guid iid = typeof(IMFTransform).GUID;
            HR.Check(activate.ActivateObject(ref iid, out mft), "Activar AAC");

            IMFMediaType pcm = NewType(MF.PCM), aac = NewType(MF.AAC);
            Set(pcm, MF.MT_AUDIO_BLOCK_ALIGN, 4); Set(pcm, MF.MT_AUDIO_AVG_BYTES, 192000);
            Set(aac, MF.MT_AUDIO_AVG_BYTES, BytesPerSecond); Set(aac, MF.MT_AAC_PAYLOAD, 0);
            if (!encoder)
            {
                // Cola de HEAACWAVEINFO mas la configuracion AAC-LC, 48 kHz, 2 canales.
                byte[] user = { 0, 0, 0x29, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x11, 0x90 };
                Guid k = MF.MT_USER_DATA;
                aac.SetBlob(ref k, user, user.Length);
            }
            HR.Check(mft.SetInputType(0, encoder ? pcm : aac, 0), "Entrada AAC");
            HR.Check(mft.SetOutputType(0, encoder ? aac : pcm, 0), "Salida AAC");
            Marshal.ReleaseComObject(pcm); Marshal.ReleaseComObject(aac);
            MFT_OUTPUT_STREAM_INFO info;
            HR.Check(mft.GetOutputStreamInfo(0, out info), "Información AAC");
            providesSamples = (info.Flags & MF.OUT_PROVIDES_SAMPLES) != 0;
            outSize = Math.Max(info.Size, 32768);
            mft.ProcessMessage(MF.MSG_BEGIN_STREAMING, IntPtr.Zero);
            mft.ProcessMessage(MF.MSG_START_OF_STREAM, IntPtr.Zero);
            return true;
        }

        static IMFMediaType NewType(Guid sub)
        {
            IMFMediaType t;
            HR.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            Guid k = MF.MT_MAJOR_TYPE, v = MF.MediaAudio;
            t.SetGUID(ref k, ref v);
            k = MF.MT_SUBTYPE; t.SetGUID(ref k, ref sub);
            Set(t, MF.MT_AUDIO_BITS, 16); Set(t, MF.MT_AUDIO_RATE, 48000); Set(t, MF.MT_AUDIO_CHANNELS, 2);
            return t;
        }
        static void Set(IMFMediaType t, Guid k, int v) { t.SetUINT32(ref k, v); }

        /// <summary>Procesa un bloque y llama a output por cada bloque que salga.</summary>
        public void Process(byte[] data, int offset, int length, Action<byte[], int> output)
        {
            IMFMediaBuffer b; IMFSample s;
            HR.Check(MF.MFCreateMemoryBuffer(length, out b), "Audio");
            HR.Check(MF.MFCreateSample(out s), "Audio");
            try
            {
                IntPtr p; int max, cur;
                b.Lock(out p, out max, out cur);
                Marshal.Copy(data, offset, p, length);
                b.Unlock(); b.SetCurrentLength(length);
                s.AddBuffer(b); s.SetSampleTime(time); time += 213333;
                int hr = mft.ProcessInput(0, s, 0);
                if (hr == MF.E_NOTACCEPTING) { while (Pull(output)) { } hr = mft.ProcessInput(0, s, 0); }
                HR.Check(hr, "Audio AAC");
            }
            finally { Marshal.ReleaseComObject(s); Marshal.ReleaseComObject(b); }
            while (Pull(output)) { }
        }

        bool Pull(Action<byte[], int> output)
        {
            IMFMediaBuffer b = null; IMFSample s = null;
            var d = new MFT_OUTPUT_DATA_BUFFER();
            if (!providesSamples)
            {
                HR.Check(MF.MFCreateSample(out s), "Audio");
                HR.Check(MF.MFCreateMemoryBuffer(outSize, out b), "Audio");
                s.AddBuffer(b);
                d.Sample = Marshal.GetComInterfaceForObject(s, typeof(IMFSample));
            }
            int status;
            int hr = mft.ProcessOutput(0, 1, ref d, out status);
            if (d.Events != IntPtr.Zero) Marshal.Release(d.Events);
            try
            {
                if (hr < 0) return false;
                IMFSample got = s ?? (IMFSample)Marshal.GetUniqueObjectForIUnknown(d.Sample);
                IMFMediaBuffer whole;
                HR.Check(got.ConvertToContiguousBuffer(out whole), "Audio");
                IntPtr p; int max, len;
                whole.Lock(out p, out max, out len);
                byte[] o = Pool.Rent(len);
                Marshal.Copy(p, o, 0, len);
                whole.Unlock();
                Marshal.ReleaseComObject(whole);
                if (s == null) Marshal.ReleaseComObject(got);
                output(o, len);
                Pool.Return(o);
                return true;
            }
            finally
            {
                if (d.Sample != IntPtr.Zero) Marshal.Release(d.Sample);
                if (b != null) Marshal.ReleaseComObject(b);
                if (s != null) Marshal.ReleaseComObject(s);
            }
        }

        public void Dispose()
        {
            if (activate != null) { activate.ShutdownObject(); Marshal.ReleaseComObject(activate); activate = null; }
            if (mft != null) { Marshal.FinalReleaseComObject(mft); mft = null; }
        }
    }
}
