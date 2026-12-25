// Codificadores simulados: envuelven a uno de verdad de este equipo y lo hacen comportarse como los de otras tarjetas
// graficas, o fallar como fallan. Los videos que salen son buenos: los hace el de verdad.
using System;
using System.Collections.Generic;
using System.Threading;
using Puente.Native;
using Puente.Video;

namespace Puente.Pruebas
{
    /// <summary>Que hace distinto el codificador simulado.</summary>
    enum Manera
    {
        /// <summary>Como el de verdad, pero exigente: pedirle una imagen sin que la haya anunciado es un error.</summary>
        Estricto,
        /// <summary>Con la primera imagen anuncia un cambio de formato y, cuando se acepta, avisa otra vez.</summary>
        CambiaAlEmpezar,
        /// <summary>Ademas, vuelve a cambiar de formato cada cuarenta imagenes.</summary>
        CambiaAMenudo,
        /// <summary>Cambia de formato con la primera imagen y no vuelve a avisar de que esta lista.</summary>
        CambiaSinAvisar,
        /// <summary>Cambia de formato con la primera imagen y despues avisa dos veces de la misma.</summary>
        CambiaYRepite,
        /// <summary>Da un error al recoger la primera imagen.</summary>
        FallaAlRecoger,
        /// <summary>Avisa de un error en lugar de anunciar la primera imagen.</summary>
        AvisaDeError,
        /// <summary>Admite imagenes y no entrega ninguna.</summary>
        Mudo,
        /// <summary>No llega a pedir ninguna imagen.</summary>
        NoPide,
        /// <summary>Pide imagenes, pero a veces las rechaza porque esta ocupado.</summary>
        Ocupado,
        /// <summary>Rechaza con un error la segunda imagen.</summary>
        RechazaLaSegunda,
        /// <summary>Funciona, y a las sesenta imagenes se estropea para siempre.</summary>
        SeEstropea,
        /// <summary>Se estropea una sola vez, a las sesenta imagenes; creado de nuevo, funciona.</summary>
        TropiezaUnaVez,
        /// <summary>Se queda mudo a las sesenta imagenes.</summary>
        Enmudece,
        /// <summary>Ni siquiera arranca.</summary>
        NoArranca
    }

    sealed class ActivadorSimulado : IMFActivate
    {
        /// <summary>Cuantas veces se ha creado cada codificador, por su nombre.</summary>
        public static readonly Dictionary<string, int> Creados = new Dictionary<string, int>();
        public static int Veces(string name) { lock (Creados) { int n; return Creados.TryGetValue(name, out n) ? n : 0; } }

        readonly IMFActivate real;
        readonly string name;
        readonly Manera how;

        public ActivadorSimulado(IMFActivate real, string name, Manera how) { this.real = real; this.name = name; this.how = how; }

        public int GetString(ref Guid key, char[] value, int size, out int length)
        {
            if (key != MF.FRIENDLY_NAME) return real.GetString(ref key, value, size, out length);
            name.CopyTo(0, value, 0, name.Length); length = name.Length;
            return 0;
        }

        public int ActivateObject(ref Guid iid, out IMFTransform transform)
        {
            transform = null;
            int turn;
            lock (Creados) { Creados.TryGetValue(name, out turn); Creados[name] = turn + 1; }
            if (how == Manera.NoArranca) return TransformadorSimulado.E_FAIL;
            IMFTransform t;
            int hr = real.ActivateObject(ref iid, out t);
            if (hr >= 0) transform = new TransformadorSimulado(t, how == Manera.TropiezaUnaVez ? (turn == 0 ? Manera.SeEstropea : Manera.Estricto) : how);
            return hr;
        }

        public int ShutdownObject() { return real.ShutdownObject(); }

        public void _01() { } public void _02() { } public void _03() { } public void _04() { } public void _05() { } public void _06() { }
        public void _07() { } public void _08() { } public void _09() { } public void _11() { } public void _12() { } public void _13() { }
        public void _14() { } public void _15() { } public void _16() { } public void _17() { } public void _18() { } public void _19() { }
        public void _20() { } public void _21() { } public void _22() { } public void _23() { } public void _24() { } public void _25() { }
        public void _26() { } public void _27() { } public void _28() { } public void _29() { } public void _30() { }
    }

    sealed class TransformadorSimulado : IMFTransform, IMFMediaEventGenerator, ICodecAPI
    {
        public const int E_FAIL = unchecked((int)0x80004005), E_UNEXPECTED = unchecked((int)0x8000FFFF);

        readonly IMFTransform real;
        readonly ICodecAPI api;
        readonly Manera how;
        readonly object gate = new object();
        readonly Queue<SucesoSimulado> queue = new Queue<SucesoSimulado>();
        bool async, broken;
        volatile bool extra;    // ha avisado una vez de mas
        int announced;          // imagenes anunciadas al programa que aun no ha recogido
        int delivered, taken;   // entregadas y admitidas
        int change;             // cambio de formato: 0 = ninguno, 1 = toca anunciarlo, 2 = a la espera de que lo acepten

        public TransformadorSimulado(IMFTransform real, Manera how)
        {
            this.real = real; this.how = how;
            api = real as ICodecAPI;
            change = how == Manera.CambiaAlEmpezar || how == Manera.CambiaAMenudo || how == Manera.CambiaSinAvisar || how == Manera.CambiaYRepite ? 1 : 0;
        }

        // ------------------------------------------------------------ avisos

        // Los avisos del de verdad pasan por una cola propia, para poder callar unos y anadir otros.
        void Listen()
        {
            var source = (IMFMediaEventGenerator)real;
            while (true)
            {
                IMFMediaEvent e;
                int hr = source.GetEvent(0, out e), type = 0, status = 0;
                if (hr >= 0) { e.GetEventType(out type); e.GetStatus(out status); System.Runtime.InteropServices.Marshal.ReleaseComObject(e); }
                if (hr >= 0 && type == MF.EV_HAVE_OUTPUT && how == Manera.AvisaDeError) { type = 1; status = E_FAIL; }
                if (hr >= 0 && type == MF.EV_HAVE_OUTPUT && (how == Manera.Mudo || (how == Manera.Enmudece && delivered >= 60))) continue;
                if (hr >= 0 && type == MF.EV_NEED_INPUT && how == Manera.NoPide) continue;
                Announce(new SucesoSimulado(type, status, hr));
                if (hr < 0) return;
            }
        }

        void Announce(SucesoSimulado e) { lock (gate) { queue.Enqueue(e); Monitor.PulseAll(gate); } }

        public int GetEvent(int flags, out IMFMediaEvent ev)
        {
            lock (gate)
            {
                if (queue.Count == 0 && flags == MF.EVENT_NO_WAIT) { ev = null; return MF.E_NO_EVENTS; }
                while (queue.Count == 0) Monitor.Wait(gate);
                SucesoSimulado e = queue.Dequeue();
                ev = e.Result < 0 ? null : e;
                if (e.Result >= 0 && e.Type == MF.EV_HAVE_OUTPUT) announced++;
                return e.Result;
            }
        }

        // ------------------------------------------------------------ imagenes

        public int ProcessInput(int id, IMFSample sample, int flags)
        {
            int n;
            lock (gate) n = taken++;
            if (broken || (how == Manera.RechazaLaSegunda && n == 1)) return E_FAIL;
            if (how == Manera.Ocupado && n % 5 == 3) { Announce(new SucesoSimulado(MF.EV_NEED_INPUT, 0, 0)); return MF.E_NOTACCEPTING; }
            return real.ProcessInput(id, sample, flags);
        }

        public int ProcessOutput(int flags, int count, ref MFT_OUTPUT_DATA_BUFFER buffer, out int status)
        {
            status = 0;
            lock (gate)
            {
                if (async)
                {
                    if (announced == 0) return E_UNEXPECTED;
                    announced--;
                    if (extra && delivered == 1) { extra = false; return E_UNEXPECTED; }
                }
                if (how == Manera.FallaAlRecoger || (how == Manera.SeEstropea && delivered >= 60)) { broken = true; return E_FAIL; }
                if (change == 1) { change = 2; return MF.E_STREAM_CHANGE; }
            }
            int hr = real.ProcessOutput(flags, count, ref buffer, out status);
            if (hr >= 0) lock (gate) { delivered++; if (how == Manera.CambiaAMenudo && delivered % 40 == 0) change = 1; }
            return hr;
        }

        public int SetOutputType(int id, IMFMediaType type, int flags)
        {
            lock (gate)
                if (change == 2)
                {
                    // Aceptado: la imagen que estaba lista se anuncia de nuevo, un poco despues.
                    change = 0;
                    if (how == Manera.CambiaSinAvisar) announced++;
                    else if (async) ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(2); Announce(new SucesoSimulado(MF.EV_HAVE_OUTPUT, 0, 0));
                        if (how == Manera.CambiaYRepite) { extra = true; Announce(new SucesoSimulado(MF.EV_HAVE_OUTPUT, 0, 0)); }
                    });
                    return 0;
                }
            return real.SetOutputType(id, type, flags);
        }

        public int GetOutputAvailableType(int id, int index, out IMFMediaType type)
        {
            return change == 2 && index == 0 ? real.GetOutputCurrentType(id, out type) : real.GetOutputAvailableType(id, index, out type);
        }

        // ------------------------------------------------------------ lo demas, tal cual

        public int GetAttributes(out IMFAttributes attrs)
        {
            int hr = real.GetAttributes(out attrs), v = 0;
            Guid k = MF.TRANSFORM_ASYNC;
            if (hr >= 0 && attrs != null && attrs.GetUINT32(ref k, out v) >= 0 && v != 0 && !async)
            {
                async = true;
                var t = new Thread(Listen); t.IsBackground = true; t.Name = "Avisos simulados";
                // Hasta que no se desbloquea, el de verdad no deja pedirle avisos.
                k = MF.TRANSFORM_ASYNC_UNLOCK; attrs.SetUINT32(ref k, 1);
                t.Start();
            }
            return hr;
        }
        public int GetStreamIDs(int inCount, int[] ins, int outCount, int[] outs) { return real.GetStreamIDs(inCount, ins, outCount, outs); }
        public int GetOutputStreamInfo(int id, out MFT_OUTPUT_STREAM_INFO info) { return real.GetOutputStreamInfo(id, out info); }
        public int GetOutputStreamAttributes(int id, out IMFAttributes attrs) { return real.GetOutputStreamAttributes(id, out attrs); }
        public int GetInputAvailableType(int id, int index, out IMFMediaType type) { return real.GetInputAvailableType(id, index, out type); }
        public int SetInputType(int id, IMFMediaType type, int flags) { return real.SetInputType(id, type, flags); }
        public int GetOutputCurrentType(int id, out IMFMediaType type) { return real.GetOutputCurrentType(id, out type); }
        public int ProcessMessage(int message, IntPtr param) { return real.ProcessMessage(message, param); }
        public int IsSupported(ref Guid key) { return api == null ? E_FAIL : api.IsSupported(ref key); }
        public int IsModifiable(ref Guid key) { return api == null ? E_FAIL : api.IsModifiable(ref key); }
        public int GetValue(ref Guid key, out SimpleVariant value) { value = new SimpleVariant(); return api == null ? E_FAIL : api.GetValue(ref key, out value); }
        public int SetValue(ref Guid key, ref SimpleVariant value) { return api == null ? E_FAIL : api.SetValue(ref key, ref value); }

        public void _01() { } public void _02() { } public void _03() { } public void _04() { } public void _05() { } public void _07() { }
        public void _09() { } public void _10() { } public void _15() { } public void _17() { } public void _18() { } public void _19() { } public void _20() { }
    }

    sealed class SucesoSimulado : IMFMediaEvent
    {
        public readonly int Type, Status, Result;
        public SucesoSimulado(int type, int status, int result) { Type = type; Status = status; Result = result; }
        public int GetEventType(out int type) { type = Type; return 0; }
        public int GetStatus(out int status) { status = Status; return 0; }

        public void _01() { } public void _02() { } public void _03() { } public void _04() { } public void _05() { } public void _06() { }
        public void _07() { } public void _08() { } public void _09() { } public void _10() { } public void _11() { } public void _12() { }
        public void _13() { } public void _14() { } public void _15() { } public void _16() { } public void _17() { } public void _18() { }
        public void _19() { } public void _20() { } public void _21() { } public void _22() { } public void _23() { } public void _24() { }
        public void _25() { } public void _26() { } public void _27() { } public void _28() { } public void _29() { } public void _30() { }
        public void _32() { }
    }
}
