// Codificacion de video con Media Foundation: la GPU si puede, y si no el codificador por software de Windows.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Native;

namespace Puente.Video
{
    public enum Codec : byte { H264 = 1, Hevc = 2 }

    /// <summary>Entrega un fotograma codificado. El receptor debe devolver data a Pool cuando termine.</summary>
    public delegate void EncodedHandler(long time, bool key, byte[] data, int length);

    /// <summary>El codificador no sirve o ha dejado de servir. La tarjeta grafica puede seguir bien: se continua con otro.</summary>
    public sealed class EncoderException : Exception { public EncoderException(string message, Exception inner) : base(message, inner) { } }

    public sealed unsafe class MfEncoder : IDisposable
    {
        static Guid iidTransform = typeof(IMFTransform).GUID;
        static Guid iidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        /// <summary>Solo para pruebas: recibe los codificadores de este equipo (por hardware o no) y devuelve los que se usaran.</summary>
        public static Func<bool, List<IMFActivate>, List<IMFActivate>> TestEncoders;

        readonly Codec codec;
        readonly int width, height, fps;
        readonly EncodedHandler output;
        readonly object gate = new object();
        readonly Queue<long> pending = new Queue<long>();
        readonly SemaphoreSlim credits = new SemaphoreSlim(0);

        IMFActivate activate;
        IMFTransform mft;
        ICodecAPI api;
        IMFMediaEventGenerator events;
        Thread pump;
        int inId, outId, outSize;
        bool providesSamples;
        volatile bool closing;
        volatile Exception failure;
        volatile int progress, delivered;
        bool renegotiated; double askAt; // tras cambiar de formato: cuando pedir la imagen si no vuelve a avisar (0 = no toca)
        byte[] header = new byte[0];
        int minQp = 20;
        string id;

        public string Name { get; private set; }
        public bool Hardware { get; private set; }
        public int Bitrate { get; private set; }
        /// <summary>Fotogramas entregados al codificador que aun no han salido.</summary>
        public int Pending { get { lock (gate) return pending.Count; } }
        /// <summary>Cambia cada vez que el codificador avanza: admite una imagen o entrega otra.</summary>
        public int Progress { get { return progress; } }

        MfEncoder(Codec codec, int width, int height, int fps, EncodedHandler output)
        {
            this.codec = codec; this.width = width; this.height = height; this.fps = fps; this.output = output;
        }

        /// <summary>
        /// Crea el mejor codificador disponible; devuelve null si no hay ninguno del tipo pedido. En skipped anota los que no se
        /// usan porque fallan, y por que.
        /// </summary>
        public static MfEncoder Create(Gpu gpu, Codec codec, int width, int height, int fps, int bitrate, bool hardware, EncodedHandler output, List<string> skipped)
        {
            MF.Startup();
            List<IMFActivate> all = Enumerate(gpu, codec, hardware);
            foreach (IMFActivate a in TestEncoders == null ? all : TestEncoders(hardware, all))
            {
                var e = new MfEncoder(codec, width, height, fps, output);
                try
                {
                    e.Identify(gpu, a, hardware);
                    string fault = FaultOf(e.id);
                    if (fault != null) { skipped.Add(fault); e.Dispose(); continue; }
                    e.Init(gpu, bitrate);
                    Log.Info("Codificador: " + e.Name + " " + width + "x" + height + "@" + fps + " " + bitrate / 1000 + " kb/s");
                    return e;
                }
                catch (Exception ex)
                {
                    Log.Warn("Codificador descartado (" + e.Name + "): " + ex.Message);
                    skipped.Add("«" + e.Name + "»: " + ex.Message);
                    e.Dispose();
                }
            }
            return null;
        }

        static List<IMFActivate> Enumerate(Gpu gpu, Codec codec, bool hardware)
        {
            var result = new List<IMFActivate>();
            var type = new MFT_REGISTER_TYPE_INFO();
            type.Major = MF.MediaVideo;
            type.Sub = codec == Codec.Hevc ? MF.HEVC : MF.H264;
            int flags = (hardware ? MF.ENUM_HARDWARE : MF.ENUM_SYNC) | MF.ENUM_SORT;
            IntPtr list = IntPtr.Zero;
            int count = 0, hr = -1;
            if (hardware)
            {
                if (gpu.Software || gpu.ManagerPtr == IntPtr.Zero) return result;
                // Solo los codificadores de la misma tarjeta que captura: asi la imagen no cruza de una GPU a otra.
                IMFAttributes attrs = null;
                try
                {
                    MF.MFCreateAttributes(out attrs, 1);
                    Guid k = MF.ENUM_ADAPTER_LUID;
                    attrs.SetBlob(ref k, BitConverter.GetBytes(gpu.Luid), 8);
                    hr = MF.MFTEnum2(MF.CatVideoEncoder, flags, IntPtr.Zero, (IntPtr)(&type), attrs, out list, out count);
                }
                catch (EntryPointNotFoundException) { hr = -1; }
                finally { if (attrs != null) Marshal.ReleaseComObject(attrs); }
            }
            // Los Windows 10 mas antiguos no dejan elegir la tarjeta y dan los codificadores de todas.
            bool any = hardware && hr < 0;
            if (hr < 0) hr = MF.MFTEnumEx(MF.CatVideoEncoder, flags, IntPtr.Zero, (IntPtr)(&type), out list, out count);
            if (hr < 0 || list == IntPtr.Zero) return result;
            for (int i = 0; i < count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                var a = (IMFActivate)Marshal.GetObjectForIUnknown(p);
                Marshal.Release(p);
                if (any && IsFromOther(VendorOf(a), gpu.VendorId)) Free(a); else result.Add(a);
            }
            Marshal.FreeCoTaskMem(list);
            return result;
        }

        /// <summary>Fabricante de la tarjeta de un codificador, como "VEN_10DE"; vacio si no lo dice.</summary>
        public static string VendorOf(IMFActivate a) { return Text(a, MF.VENDOR_ID) ?? ""; }

        /// <summary>El codificador es de una tarjeta de otro fabricante: no puede leer las imagenes de esta.</summary>
        public static bool IsFromOther(string vendor, int gpuVendor)
        {
            int v;
            return gpuVendor != 0 && vendor.StartsWith("VEN_", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(vendor.Substring(4), System.Globalization.NumberStyles.HexNumber, null, out v) && v != gpuVendor;
        }

        static string Text(IMFActivate a, Guid key)
        {
            var t = new char[256]; int n;
            return a.GetString(ref key, t, t.Length, out n) >= 0 ? new string(t, 0, n) : null;
        }

        void Identify(Gpu gpu, IMFActivate a, bool hardware)
        {
            activate = a; Hardware = hardware;
            Name = Text(a, MF.FRIENDLY_NAME) ?? "codificador";
            id = Name + "|" + (hardware ? gpu.Luid : 0) + "|" + codec + "|" + width + "x" + height;
        }

        void Init(Gpu gpu, int bitrate)
        {
            Bitrate = bitrate;
            HR.Check(activate.ActivateObject(ref iidTransform, out mft), "Activar codificador");

            Guid key;
            IMFAttributes attrs;
            bool async = false;
            if (mft.GetAttributes(out attrs) >= 0 && attrs != null)
            {
                int v;
                key = MF.TRANSFORM_ASYNC;
                async = attrs.GetUINT32(ref key, out v) >= 0 && v != 0;
                if (async) { key = MF.TRANSFORM_ASYNC_UNLOCK; HR.Check(attrs.SetUINT32(ref key, 1), "Desbloquear codificador"); }
                key = MF.API_LOW_LATENCY; attrs.SetUINT32(ref key, 1);
                Marshal.ReleaseComObject(attrs);
            }
            if (Hardware) HR.Check(mft.ProcessMessage(MF.MSG_SET_D3D_MANAGER, gpu.ManagerPtr), "El codificador no acepta Direct3D 11");

            var ins = new int[1]; var outs = new int[1];
            if (mft.GetStreamIDs(1, ins, 1, outs) >= 0) { inId = ins[0]; outId = outs[0]; }

            api = mft as ICodecAPI;
            Configure(bitrate);
            SetTypes(bitrate);
            Configure(bitrate);
            ReadOutputInfo();

            if (async)
            {
                events = (IMFMediaEventGenerator)mft;
                pump = Util.Start("Codificador", ThreadPriority.AboveNormal, PumpEvents);
            }
            HR.Check(mft.ProcessMessage(MF.MSG_BEGIN_STREAMING, IntPtr.Zero), "Iniciar codificador");
            HR.Check(mft.ProcessMessage(MF.MSG_START_OF_STREAM, IntPtr.Zero), "Iniciar flujo");
        }

        int Set(Guid key, SimpleVariant value) { return api != null ? api.SetValue(ref key, ref value) : -1; }


        // Baja latencia, sin fotogramas B y sin fotogramas clave periodicos: solo se envian cuando hacen falta.
        void Configure(int bitrate)
        {
            Set(MF.API_LOW_LATENCY, SimpleVariant.Bool(true));
            // Tasa variable con tope y calidad acotada: un cambio pequeno ocupa decimas de KB. Con tasa constante
            // el codificador gastaria siempre el maximo (medido: 40 KB frente a 0,3 KB por fotograma).
            if (Set(MF.API_RATE_CONTROL, SimpleVariant.UInt(1)) < 0) Set(MF.API_RATE_CONTROL, SimpleVariant.UInt(0));
            Set(MF.API_MIN_QP, SimpleVariant.UInt(minQp));
            Set(MF.API_MEAN_BITRATE, SimpleVariant.UInt(bitrate));
            Set(MF.API_MAX_BITRATE, SimpleVariant.UInt(bitrate));
            Set(MF.API_BUFFER_SIZE, SimpleVariant.UInt(BufferBytes(bitrate)));
            Set(MF.API_B_COUNT, SimpleVariant.UInt(0));
            Set(MF.API_GOP_SIZE, SimpleVariant.UInt(1 << 20));
            Set(MF.API_CABAC, SimpleVariant.Bool(true));
            if (!Hardware) Set(MF.API_QUALITY_VS_SPEED, SimpleVariant.UInt(20));
        }

        // Un cuarto de segundo de margen: deja que un cambio de pantalla completo salga nitido sin formar cola.
        static int BufferBytes(int bitrate) { return Math.Max(bitrate / 8 / 4, 16 * 1024); }

        void SetTypes(int bitrate)
        {
            IMFMediaType t;
            HR.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            try
            {
                SetGuid(t, MF.MT_MAJOR_TYPE, MF.MediaVideo);
                SetGuid(t, MF.MT_SUBTYPE, codec == Codec.Hevc ? MF.HEVC : MF.H264);
                SetInt(t, MF.MT_AVG_BITRATE, bitrate);
                SetInt(t, MF.MT_PROFILE, codec == Codec.Hevc ? 1 : 100);
                Geometry(t);
                int hr = mft.SetOutputType(outId, t, 0);
                if (hr < 0 && codec == Codec.H264)
                {
                    SetInt(t, MF.MT_PROFILE, 77);
                    hr = mft.SetOutputType(outId, t, 0);
                }
                HR.Check(hr, "Formato de salida no admitido");
            }
            finally { Marshal.ReleaseComObject(t); }

            HR.Check(MF.MFCreateMediaType(out t), "MFCreateMediaType");
            try
            {
                SetGuid(t, MF.MT_MAJOR_TYPE, MF.MediaVideo);
                SetGuid(t, MF.MT_SUBTYPE, MF.NV12);
                Geometry(t);
                HR.Check(mft.SetInputType(inId, t, 0), "Formato de entrada no admitido");
            }
            finally { Marshal.ReleaseComObject(t); }
        }

        void Geometry(IMFMediaType t)
        {
            SetLong(t, MF.MT_FRAME_SIZE, ((long)width << 32) | (uint)height);
            SetLong(t, MF.MT_FRAME_RATE, ((long)fps << 32) | 1);
            SetLong(t, MF.MT_PIXEL_ASPECT, (1L << 32) | 1);
            SetInt(t, MF.MT_INTERLACE, 2);
            SetInt(t, MF.MT_YUV_MATRIX, 1);      // BT.709
            SetInt(t, MF.MT_NOMINAL_RANGE, 2);   // 16-235
            SetInt(t, MF.MT_PRIMARIES, 2);
            SetInt(t, MF.MT_TRANSFER, 5);
        }

        static void SetGuid(IMFMediaType t, Guid k, Guid v) { t.SetGUID(ref k, ref v); }
        static void SetInt(IMFMediaType t, Guid k, int v) { t.SetUINT32(ref k, v); }
        static void SetLong(IMFMediaType t, Guid k, long v) { t.SetUINT64(ref k, v); }

        void ReadOutputInfo()
        {
            MFT_OUTPUT_STREAM_INFO info;
            HR.Check(mft.GetOutputStreamInfo(outId, out info), "GetOutputStreamInfo");
            providesSamples = (info.Flags & (MF.OUT_PROVIDES_SAMPLES | MF.OUT_CAN_PROVIDE_SAMPLES)) != 0;
            outSize = Math.Max(info.Size, width * height * 3 / 2);
            IMFMediaType t;
            if (mft.GetOutputCurrentType(outId, out t) < 0 || t == null) return;
            Guid key = new Guid("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3"); // MF_MT_MPEG_SEQUENCE_HEADER
            int size, got;
            if (t.GetBlobSize(ref key, out size) >= 0 && size > 0)
            {
                var b = new byte[size];
                if (t.GetBlob(ref key, b, size, out got) >= 0) header = b;
            }
            Marshal.ReleaseComObject(t);
        }

        public void SetBitrate(int bitrate)
        {
            if (bitrate == Bitrate) return;
            Bitrate = bitrate;
            Set(MF.API_MAX_BITRATE, SimpleVariant.UInt(bitrate));
            Set(MF.API_MEAN_BITRATE, SimpleVariant.UInt(bitrate));
            Set(MF.API_BUFFER_SIZE, SimpleVariant.UInt(BufferBytes(bitrate)));
        }

        /// <summary>Calidad maxima permitida para los siguientes fotogramas (QP: mas alto = mas ligero).</summary>
        public void SetMinQp(int qp)
        {
            if (qp == minQp) return;
            minQp = qp;
            Set(MF.API_MIN_QP, SimpleVariant.UInt(qp));
        }

        // ------------------------------------------------------------ entrada

        /// <summary>Codifica una textura NV12. Devuelve falso si el codificador sigue ocupado tras la espera.</summary>
        public bool SubmitTexture(IntPtr texture, long time, bool key, int timeoutMs)
        {
            Check();
            if (events != null && !credits.Wait(timeoutMs)) { Check(); return false; }
            bool taken;
            try
            {
                IMFMediaBuffer buffer;
                HR.Check(MF.MFCreateDXGISurfaceBuffer(ref iidTexture, texture, 0, 0, out buffer), "MFCreateDXGISurfaceBuffer");
                try
                {
                    int max;
                    if (buffer.GetMaxLength(out max) >= 0) buffer.SetCurrentLength(max);
                    taken = Feed(buffer, time, key);
                    if (events == null) while (ReadOutput()) { }
                    else if (!taken) credits.Release(); // la imagen que pidio sigue pendiente
                }
                finally { Marshal.ReleaseComObject(buffer); }
            }
            catch (NativeException e) { throw Broken(e); }
            Check();
            return taken;
        }

        /// <summary>Codifica planos NV12 en memoria (codificador por software, sincrono).</summary>
        public void SubmitPlanes(byte* y, int yPitch, byte* uv, int uvPitch, long time, bool key)
        {
            int size = width * height * 3 / 2;
            IMFMediaBuffer buffer;
            HR.Check(MF.MFCreateMemoryBuffer(size, out buffer), "MFCreateMemoryBuffer");
            try
            {
                IntPtr p; int max, cur;
                HR.Check(buffer.Lock(out p, out max, out cur), "Lock");
                byte* d = (byte*)p;
                for (int i = 0; i < height; i++, d += width) Win32.CopyMemory((IntPtr)d, (IntPtr)(y + i * yPitch), (IntPtr)width);
                for (int i = 0; i < height / 2; i++, d += width) Win32.CopyMemory((IntPtr)d, (IntPtr)(uv + i * uvPitch), (IntPtr)width);
                buffer.Unlock();
                buffer.SetCurrentLength(size);
                Feed(buffer, time, key);
                while (ReadOutput()) { }
            }
            catch (NativeException e) { throw Broken(e); }
            finally { Marshal.ReleaseComObject(buffer); }
        }

        // Devuelve falso si el codificador, aunque habia pedido otra imagen, todavia no la admite.
        bool Feed(IMFMediaBuffer buffer, long time, bool key)
        {
            IMFSample sample;
            HR.Check(MF.MFCreateSample(out sample), "MFCreateSample");
            try
            {
                sample.AddBuffer(buffer);
                sample.SetSampleTime(time);
                sample.SetSampleDuration(10000000L / fps);
                if (key) Set(MF.API_FORCE_KEY, SimpleVariant.UInt(1));
                lock (gate) pending.Enqueue(time);
                int hr = mft.ProcessInput(inId, sample, 0);
                if (hr == MF.E_NOTACCEPTING && events == null) { while (ReadOutput()) { } hr = mft.ProcessInput(inId, sample, 0); }
                if (hr == MF.E_NOTACCEPTING && events != null) { Forget(time); return false; }
                HR.Check(hr, "ProcessInput");
                progress++;
                return true;
            }
            finally { Marshal.ReleaseComObject(sample); }
        }

        void Forget(long time)
        {
            lock (gate) for (int n = pending.Count; n > 0; n--) { long t = pending.Dequeue(); if (t != time) pending.Enqueue(t); }
        }

        /// <summary>Lanza el error si el codificador ha fallado en su propio hilo.</summary>
        public void Check() { Exception f = failure; if (f != null) throw Broken(f); }

        /// <summary>Quien lo usa se ha cansado de esperarlo.</summary>
        public void GiveUp() { throw Broken(new TimeoutException("no entrega imágenes")); }

        EncoderException Broken(Exception e) { return new EncoderException("«" + Name + "»: " + e.Message, e); }

        // ------------------------------------------------------------ los que fallan

        sealed class Fault { public double At, Until; public int Points; public string Why; }
        static readonly Dictionary<string, Fault> faults = new Dictionary<string, Fault>();
        const int Out = 3;
        const double RestMs = 30 * 60000;

        /// <summary>
        /// Anota un fallo. El que aun no ha entregado ninguna imagen queda apartado a la primera, o a la segunda si no es seguro que
        /// la culpa sea suya; el que funcionaba, al tercer tropiezo en poco tiempo. Media hora despues se le da otra oportunidad.
        /// </summary>
        public void Blame(Exception e, bool sure)
        {
            if (!sure && delivered == 0 && Pending == 0) return; // ni siquiera estaba trabajando
            lock (faults)
            {
                Fault f; double now = Clock.Ms;
                if (!faults.TryGetValue(id, out f) || now - f.At > 60000) faults[id] = f = new Fault();
                f.At = now; f.Why = e is EncoderException ? e.Message : "«" + Name + "»: " + e.Message;
                f.Points += delivered > 0 ? 1 : sure ? Out : Out - 1;
                if (f.Points < Out) return;
                f.Until = now + RestMs;
                Log.Warn("Codificador apartado durante media hora: " + f.Why);
            }
        }

        // Por que esta apartado, o null si se puede usar.
        static string FaultOf(string id)
        {
            lock (faults) { Fault f; return faults.TryGetValue(id, out f) && Clock.Ms < f.Until ? f.Why : null; }
        }

        /// <summary>Solo para pruebas: olvida los fallos anteriores.</summary>
        public static void TestForget() { lock (faults) faults.Clear(); }

        // ------------------------------------------------------------ salida

        void PumpEvents()
        {
            try
            {
                while (!closing)
                {
                    IMFMediaEvent ev;
                    int hr = events.GetEvent(askAt > 0 ? MF.EVENT_NO_WAIT : 0, out ev);
                    if (hr == MF.E_SHUTDOWN || closing) return;
                    if (hr == MF.E_NO_EVENTS)
                    {
                        if (Clock.Ms < askAt) Thread.Sleep(1); else { askAt = 0; ReadOutput(); }
                        continue;
                    }
                    HR.Check(hr, "GetEvent");
                    int type, status;
                    ev.GetEventType(out type);
                    ev.GetStatus(out status);
                    Free(ev);
                    HR.Check(status, "Evento del codificador");
                    if (type == MF.EV_NEED_INPUT) credits.Release();
                    else if (type == MF.EV_HAVE_OUTPUT) { askAt = 0; ReadOutput(); }
                }
            }
            catch (Exception e) { if (!closing) failure = e; } // lo recoge Check
        }

        bool ReadOutput()
        {
            for (int attempt = 0; attempt < 3; attempt++)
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
                var data = new MFT_OUTPUT_DATA_BUFFER();
                data.StreamId = outId; data.Sample = ownPtr;
                int status;
                int hr = mft.ProcessOutput(0, 1, ref data, out status);
                if (data.Events != IntPtr.Zero) Marshal.Release(data.Events);
                try
                {
                    if (hr == MF.E_NEED_MORE_INPUT) return false;
                    if (hr == MF.E_STREAM_CHANGE)
                    {
                        Renegotiate();
                        if (events == null) continue;
                        // Los de la tarjeta grafica avisan otra vez cuando la imagen esta lista en el formato nuevo. Pedirla antes es
                        // un error (E_UNEXPECTED), y dejaba sin video a los que cambian de formato nada mas empezar. Por si alguno
                        // no avisa, se le pide un poco despues.
                        renegotiated = true; askAt = Clock.Ms + 100;
                        return false;
                    }
                    // Con tanto aviso, puede que aun no haya nada. Si no llega a haberlo, lo nota quien espera la imagen.
                    if (hr == HR.E_UNEXPECTED && renegotiated) return false;
                    HR.Check(hr, "ProcessOutput");
                    if (data.Sample == IntPtr.Zero) return false;
                    if (own != null) Deliver(own);
                    else
                    {
                        var s = (IMFSample)Marshal.GetUniqueObjectForIUnknown(data.Sample);
                        try { Deliver(s); } finally { Marshal.ReleaseComObject(s); }
                    }
                    return true;
                }
                finally
                {
                    if (data.Sample != IntPtr.Zero) Marshal.Release(data.Sample);
                    if (own != null) Marshal.ReleaseComObject(own);
                }
            }
            return false;
        }

        void Renegotiate()
        {
            IMFMediaType t;
            HR.Check(mft.GetOutputAvailableType(outId, 0, out t), "Cambio de formato");
            try { HR.Check(mft.SetOutputType(outId, t, 0), "Cambio de formato"); }
            finally { Marshal.ReleaseComObject(t); }
            ReadOutputInfo();
        }

        void Deliver(IMFSample sample)
        {
            long time;
            if (sample.GetSampleTime(out time) < 0) time = -1;
            lock (gate)
            {
                // Los fotogramas salen en orden; si el codificador se ha saltado alguno, se descarta su marca.
                bool known = pending.Contains(time);
                while (pending.Count > 0)
                {
                    long t = pending.Dequeue();
                    if (!known) { time = t; break; }
                    if (t == time) break;
                }
            }
            IMFMediaBuffer buffer;
            HR.Check(sample.ConvertToContiguousBuffer(out buffer), "ConvertToContiguousBuffer");
            try
            {
                IntPtr p; int max, len;
                HR.Check(buffer.Lock(out p, out max, out len), "Lock");
                byte[] result;
                bool key;
                int total;
                try
                {
                    bool parameters;
                    key = Bitstream.Inspect((byte*)p, len, codec, out parameters);
                    int extra = key && !parameters ? header.Length : 0;
                    total = len + extra;
                    result = Pool.Rent(total);
                    if (extra > 0) Buffer.BlockCopy(header, 0, result, 0, extra);
                    Marshal.Copy(p, result, extra, len);
                }
                finally { buffer.Unlock(); }
                if (closing) { Pool.Return(result); return; } // el flujo ya es otro
                delivered++; progress++;
                output(time, key, result, total);
            }
            finally { Marshal.ReleaseComObject(buffer); }
        }

        // Los codificadores simulados de las pruebas son objetos normales, no de COM.
        static void Free(object o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }

        public void Dispose()
        {
            closing = true;
            if (mft != null) mft.ProcessMessage(MF.MSG_END_STREAMING, IntPtr.Zero);
            if (activate != null) activate.ShutdownObject();
            credits.Release();
            if (pump != null && Thread.CurrentThread != pump) pump.Join(2000);
            if (mft != null) { if (Marshal.IsComObject(mft)) Marshal.FinalReleaseComObject(mft); mft = null; api = null; events = null; }
            if (activate != null) { Free(activate); activate = null; }
        }
    }

    /// <summary>Lectura minima del flujo H.264 / HEVC en formato Annex B.</summary>
    public static unsafe class Bitstream
    {
        /// <summary>Indica si es un fotograma clave y si trae consigo los parametros del flujo (SPS).</summary>
        public static bool Inspect(byte* p, int length, Codec codec, out bool parameters)
        {
            parameters = false;
            for (int i = 0; i + 3 < length; i++)
            {
                if (p[i] != 0 || p[i + 1] != 0 || p[i + 2] != 1) continue;
                int b = p[i + 3];
                if (codec == Codec.H264)
                {
                    int t = b & 31;
                    if (t == 7) parameters = true;
                    else if (t == 5) return true;
                    else if (t == 1) return false;
                }
                else
                {
                    int t = (b >> 1) & 63;
                    if (t == 33) parameters = true;
                    else if (t >= 16 && t <= 21) return true;
                    else if (t < 10) return false;
                }
                i += 3;
            }
            return false;
        }
    }
}
